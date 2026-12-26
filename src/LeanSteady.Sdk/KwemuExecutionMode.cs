namespace LeanSteady.Sdk;

/// <summary>Controls how kwemu executes AArch64 guest userspace.</summary>
public enum KwemuExecutionMode
{
    /// <summary>Interpret guest instructions. This is the default.</summary>
    Interpreter,

    /// <summary>Offer bounded JIT compilation to the pinned kernel, with interpreter fallback.</summary>
    Jit,
}
