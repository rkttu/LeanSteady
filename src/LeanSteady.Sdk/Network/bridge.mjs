import { NetStack } from "./upstream/js/core/net.ts";
import { directBackend } from "./upstream/js/node/net.ts";

const maxFrame = 14 + 65535;
const backend = directBackend();
const stack = new NetStack({ backend, log: message => process.stderr.write(message + "\n") });
let congested = false;
process.stdout.on("drain", () => { congested = false; });
stack.output = frame => {
    if (congested || frame.length > maxFrame) return;
    const packet = Buffer.allocUnsafe(4 + frame.length);
    packet.writeUInt32LE(frame.length);
    packet.set(frame, 4);
    congested = !process.stdout.write(packet);
};

process.stdout.write(Buffer.concat([Buffer.from("KWN1"), stack.mac]));
let pending = Buffer.alloc(0);
try {
    for await (const chunk of process.stdin) {
        pending = pending.length ? Buffer.concat([pending, chunk]) : chunk;
        while (pending.length >= 4) {
            const length = pending.readUInt32LE();
            if (length < 14 || length > maxFrame) throw new Error("Invalid kwnet frame length.");
            if (pending.length < 4 + length) break;
            stack.send(pending.subarray(4, 4 + length));
            pending = pending.subarray(4 + length);
        }
    }
} finally {
    stack.close();
    backend.close();
}
