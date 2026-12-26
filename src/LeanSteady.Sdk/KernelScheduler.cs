using Wasmtime;

internal sealed class KernelScheduler
{
    private const int StackBytes = 128 * 1024;
    private const int HeaderBytes = 2 * sizeof(int);
    private const int Rewinding = 2;

    private readonly Dictionary<long, Frame> _parked = new();
    private readonly Stack<int> _freeSlots = new();
    private Memory _stackMemory = null!;
    private Action _start = null!;
    private Action<long, long> _retFromFork = null!;
    private Action<int> _startUnwind = null!;
    private Action _stopUnwind = null!;
    private Action<int> _startRewind = null!;
    private Action _stopRewind = null!;
    private Func<int> _getState = null!;
    private Frame _current;
    private SwitchRequest? _request;
    private long _resumingFrom;

    public int Switches { get; private set; }
    public int Resumes { get; private set; }

    public void Define(Linker linker, string module, CancellationToken cancellationToken)
    {
        linker.DefineFunction<long, long, int, int, long>(module, "wasm_switch_to", SwitchTask);

        long SwitchTask(long previous, long next, int nextIsNew, int previousDead)
        {
            try
            {
                return Switch(previous, next, nextIsNew, previousDead);
            }
            catch (TrapException ex) when (ex.Type == TrapCode.Interrupt && cancellationToken.IsCancellationRequested)
            {
                // A reentrant trap loses its code when Wasmtime carries it across a host callback.
                throw new OperationCanceledException("The Linux guest was stopped.", ex, cancellationToken);
            }
        }
    }

    public void Run(Instance instance)
    {
        _stackMemory = instance.GetMemory("poc_asyncify_memory") ?? throw Missing("poc_asyncify_memory");
        _start = instance.GetAction("_start") ?? throw Missing("_start");
        _retFromFork = instance.GetAction<long, long>("ret_from_fork") ?? throw Missing("ret_from_fork");
        _startUnwind = instance.GetAction<int>("asyncify_start_unwind") ?? throw Missing("asyncify_start_unwind");
        _stopUnwind = instance.GetAction("asyncify_stop_unwind") ?? throw Missing("asyncify_stop_unwind");
        _startRewind = instance.GetAction<int>("asyncify_start_rewind") ?? throw Missing("asyncify_start_rewind");
        _stopRewind = instance.GetAction("asyncify_stop_rewind") ?? throw Missing("asyncify_stop_rewind");
        _getState = instance.GetFunction<int>("asyncify_get_state") ?? throw Missing("asyncify_get_state");

        for (int offset = 0; offset + StackBytes <= _stackMemory.GetLength(); offset += StackBytes)
        {
            _freeSlots.Push(offset);
        }

        _current = NewFrame(null, 0);
        _start();
        while (_request is { } request)
        {
            _stopUnwind();
            _request = null;
            if (request.PreviousDead)
            {
                _freeSlots.Push(_current.Offset);
            }
            else
            {
                _parked.Add(request.Previous, _current);
            }

            if (request.NextIsNew)
            {
                if (_parked.Remove(request.Next, out Frame oldFrame))
                {
                    _freeSlots.Push(oldFrame.Offset);
                }

                _current = NewFrame(request.Previous, request.Next);
            }
            else
            {
                if (!_parked.Remove(request.Next, out _current))
                {
                    throw new InvalidOperationException($"Kernel requested an unknown task 0x{request.Next:x}.");
                }

                _resumingFrom = request.Previous;
                _startRewind(_current.Offset);
            }

            // Asyncify rewinds through the same export and arguments used to enter this task.
            if (_current.ForkedFrom is long parent)
            {
                _retFromFork(parent, _current.Task);
            }
            else
            {
                _start();
            }
        }

        throw new InvalidOperationException("The kernel returned without switching tasks or powering off.");
    }

    private long Switch(long previous, long next, int nextIsNew, int previousDead)
    {
        if (_getState() == Rewinding)
        {
            _stopRewind();
            Resumes++;
            return _resumingFrom;
        }

        Switches++;
        _request = new SwitchRequest(previous, next, nextIsNew != 0, previousDead != 0);
        _stackMemory.WriteInt32(_current.Offset, _current.Offset + HeaderBytes);
        _stackMemory.WriteInt32(_current.Offset + sizeof(int), _current.Offset + StackBytes);
        _startUnwind(_current.Offset);
        return 0;
    }

    private Frame NewFrame(long? forkedFrom, long task)
    {
        if (!_freeSlots.TryPop(out int offset))
        {
            throw new InvalidOperationException("The PoC ran out of space for suspended guest tasks.");
        }

        return new Frame(forkedFrom, task, offset);
    }

    private static InvalidOperationException Missing(string export) => new($"Missing kernel export {export}.");

    private readonly record struct Frame(long? ForkedFrom, long Task, int Offset);
    private readonly record struct SwitchRequest(long Previous, long Next, bool NextIsNew, bool PreviousDead);
}
