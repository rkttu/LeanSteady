import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { stripVTControlCharacters } from 'node:util';

const [, , artifacts, logDirectory, mode, host, ...entryPoint] = process.argv;
if (!host || !artifacts || !logDirectory) {
    throw new Error('Run this test through leansteady --verify.');
}

const logRoot = realpathSync(logDirectory);
const testRoot = mkdtempSync(join(logRoot, 'mount-check-'));
let session;
let transcript = '';
let exitCode;
let terminalError;

function quoteShell(value) {
    return `'${value.replaceAll("'", "'\\''")}'`;
}

function startTerminal(args, scratch) {
    const env = { ...process.env, TERM: 'xterm' };
    if (process.platform === 'win32') {
        const require = createRequire(import.meta.url);
        const pty = require('node-pty');
        const terminal = pty.spawn(host, args, {
            cols: 160, rows: 32, env: { ...env, TEMP: scratch, TMP: scratch }
        });
        terminal.onData(data => { transcript += data; });
        terminal.onExit(event => { exitCode = event.exitCode; });
        return terminal;
    }

    const command = 'exec ' + [host, ...args].map(quoteShell).join(' ');
    const terminal = spawn('script', ['-qef', '-c', command, '/dev/null'], {
        env: { ...env, SHELL: '/bin/sh', TMPDIR: scratch }
    });
    for (const stream of [terminal.stdout, terminal.stderr]) {
        stream.setEncoding('utf8');
        stream.on('data', data => { transcript += data; });
    }
    terminal.on('error', error => { terminalError = error; });
    terminal.stdin.on('error', error => { terminalError = error; });
    terminal.on('close', (code, signal) => { exitCode = signal ? `signal ${signal}` : code; });
    return { write: data => terminal.stdin.write(data), kill: () => terminal.kill() };
}

async function waitFor(condition, action, timeoutMs = 20_000, waitingForExit = false) {
    const deadline = Date.now() + timeoutMs;
    while (!condition()) {
        if (terminalError) throw terminalError;
        if (!waitingForExit && exitCode !== undefined) {
            throw new Error(`The terminal exited with status ${exitCode} while waiting for ${action}.`);
        }
        if (Date.now() >= deadline) throw new Error(`Timed out waiting for ${action}.`);
        await delay(40);
    }
}

async function runCommand(command, checkpoint, expected = []) {
    const start = transcript.length;
    session.write(`${command}; printf '%s%s\\n' 'CHECK_' '${checkpoint}'\r`);
    const outputLines = () => stripVTControlCharacters(transcript.slice(start)).replaceAll('\r', '').split('\n');
    await waitFor(() => outputLines().includes(`CHECK_${checkpoint}`), checkpoint);
    const lines = outputLines();
    for (const line of expected) {
        assert.ok(lines.includes(line), `${checkpoint}: missing guest output ${line}`);
    }
}

try {
    const input = join(testRoot, 'read only');
    const output = join(testRoot, 'writable');
    const nested = join(testRoot, 'nested');
    const legacy = join(testRoot, 'legacy');
    const scratch = join(testRoot, 'scratch');
    for (const path of [input, output, nested, legacy, scratch]) mkdirSync(path);
    mkdirSync(join(output, 'nested'));
    writeFileSync(join(input, 'seed.txt'), 'READ_ONLY_SEED\n');
    writeFileSync(join(output, 'seed.txt'), 'WRITABLE_SEED\n');
    writeFileSync(join(nested, 'seed.txt'), 'NESTED_SEED\n');
    writeFileSync(join(legacy, 'seed.txt'), 'LEGACY_SEED\n');
    const payload = Buffer.alloc(1_310_720);
    for (let index = 0; index < payload.length; index++) payload[index] = index % 256;
    writeFileSync(join(input, 'payload.bin'), payload);

    const guestInput = "/input project's";
    const guestPath = quoteShell(guestInput);
    session = startTerminal([...entryPoint, '--interactive',
        '--mount', nested, '--at', '/work/out/nested', '--read-only',
        '--mount', legacy,
        '--mount', output, '--at', '/work/out',
        '--mount', input, '--at', guestInput, '--read-only',
        ...(mode === 'jit' ? ['--jit'] : []), artifacts], scratch);
    await waitFor(() => transcript.includes('~ #'), 'the BusyBox prompt', 120_000);

    await runCommand(`cat ${guestPath}/seed.txt /work/out/seed.txt /work/out/nested/seed.txt /mnt/host/seed.txt`,
        'MOUNTS', ['READ_ONLY_SEED', 'WRITABLE_SEED', 'NESTED_SEED', 'LEGACY_SEED']);
    await runCommand(`(printf changed > ${guestPath}/seed.txt) || echo GUEST_RO_BLOCKED`,
        'GUEST_RO', ['GUEST_RO_BLOCKED']);

    // Mount the same export without the guest's ro flag to exercise the server's own access check.
    await runCommand('/usr/bin/kwbox 9p host /tmp/check-ro && cat /tmp/check-ro/seed.txt', 'SECOND_MOUNT', ['READ_ONLY_SEED']);
    await runCommand('(printf changed > /tmp/check-ro/seed.txt) || echo SERVER_TRUNCATE_BLOCKED',
        'SERVER_TRUNCATE', ['SERVER_TRUNCATE_BLOCKED']);
    await runCommand('touch /tmp/check-ro/new || echo SERVER_CREATE_BLOCKED', 'SERVER_CREATE', ['SERVER_CREATE_BLOCKED']);
    await runCommand('rm /tmp/check-ro/seed.txt || echo SERVER_REMOVE_BLOCKED', 'SERVER_REMOVE', ['SERVER_REMOVE_BLOCKED']);
    assert.equal(readFileSync(join(input, 'seed.txt'), 'utf8'), 'READ_ONLY_SEED\n');
    assert.deepEqual(readdirSync(input).sort(), ['payload.bin', 'seed.txt']);

    await runCommand(`cp ${guestPath}/payload.bin /work/out/copied.bin & a=$!; dd if=/dev/zero of=/mnt/host/parallel.bin bs=65536 count=20 & b=$!; wait $a && wait $b && echo PARALLEL_OK`,
        'TRANSFERS', ['PARALLEL_OK']);
    assert.deepEqual(readFileSync(join(output, 'copied.bin')), payload);
    assert.deepEqual(readFileSync(join(legacy, 'parallel.bin')), Buffer.alloc(payload.length));

    await runCommand('umount /tmp/check-ro && umount /work/out/nested && printf live > /work/out/after.txt && cat /mnt/host/seed.txt',
        'UNMOUNT', ['LEGACY_SEED']);
    assert.equal(readFileSync(join(output, 'after.txt'), 'utf8'), 'live');
    assert.equal(readFileSync(join(nested, 'seed.txt'), 'utf8'), 'NESTED_SEED\n');

    session.write('exit\r');
    await waitFor(() => exitCode !== undefined, 'guest shutdown', 20_000, true);
    assert.equal(exitCode, 0, 'interactive host exit code');
    assert.match(stripVTControlCharacters(transcript), /\[host\] Guest exit 0/);
    assert.deepEqual(readdirSync(scratch), [], 'the host should remove the temporary initramfs');
    console.log('Mount verification passed: four paths, guest and server read-only checks, parallel transfers, and isolated unmount.');
} catch (error) {
    console.error(stripVTControlCharacters(transcript).slice(-4_000));
    console.error(error);
    process.exitCode = 1;
} finally {
    if (session && exitCode === undefined) {
        session.kill();
        await waitFor(() => exitCode !== undefined, 'terminal cleanup', 5_000, true).catch(() => {});
    }
    writeFileSync(join(logRoot, 'mounts.log'), transcript);
    const verifiedRoot = realpathSync(testRoot);
    assert.equal(dirname(verifiedRoot), logRoot, 'verification fixture location');
    rmSync(verifiedRoot, { recursive: true });
}

if (process.platform === 'win32') {
    // node-pty can keep a ConPTY worker alive after the child reports its exit.
    await Promise.all([process.stdout, process.stderr].map(stream => new Promise(resolve => stream.write('', resolve))));
    process.exit(process.exitCode ?? 0);
}
