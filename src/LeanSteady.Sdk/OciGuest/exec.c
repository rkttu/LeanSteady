/* SPDX-License-Identifier: LGPL-3.0-only */
/*
 * ARM64 Linux launcher for the LeanSteady OCI guest.
 * No libc or dynamic loader is available in an arbitrary image.
 *
 * clang --target=aarch64-linux-gnu -fuse-ld=lld -Os -ffreestanding \
 *   -fno-stack-protector -nostdlib -static -Wl,--build-id=none,-z,noexecstack,-s \
 *   -o exec.arm64 exec.c
 */

enum {
    SYS_CHDIR = 49, SYS_WRITE = 64, SYS_EXIT = 93, SYS_SETGID = 144,
    SYS_SETUID = 146, SYS_SETGROUPS = 159, SYS_EXECVE = 221,
    ERR_NOENT = 2, ERR_NOTDIR = 20, PATH_LIMIT = 4096
};

static long invoke(long number, long first, long second, long third)
{
    register long x8 __asm__("x8") = number;
    register long x0 __asm__("x0") = first;
    register long x1 __asm__("x1") = second;
    register long x2 __asm__("x2") = third;
    __asm__ volatile("svc #0" : "+r"(x0) : "r"(x1), "r"(x2), "r"(x8) : "memory");
    return x0;
}

static unsigned length(const char *text)
{
    unsigned size = 0;
    while (text[size])
        size++;
    return size;
}

static __attribute__((noreturn)) void fail(const char *message, int status)
{
    invoke(SYS_WRITE, 2, (long)message, length(message));
    invoke(SYS_EXIT, status, 0, 0);
    __builtin_unreachable();
}

static unsigned id(const char *text)
{
    unsigned long value = 0;
    const char *digit = text;
    for (; *digit >= '0' && *digit <= '9'; digit++) {
        value = value * 10 + (unsigned)(*digit - '0');
        if (value >= 4294967295UL)
            break;
    }
    if (!*text || *digit)
        fail("Invalid OCI process identity or argument count.\n", 125);
    return (unsigned)value;
}

static long execute(char **command, char **environment)
{
    const char *file = command[0];
    for (const char *character = file; *character; character++)
        if (*character == '/')
            return invoke(SYS_EXECVE, (long)file, (long)command, (long)environment);

    const char *path = "/bin:/usr/bin";
    for (char **entry = environment; *entry; entry++) {
        const char *value = *entry;
        if (value[0] == 'P' && value[1] == 'A' && value[2] == 'T' && value[3] == 'H' && value[4] == '=') {
            path = value + 5;
            break;
        }
    }

    char candidate[PATH_LIMIT];
    unsigned file_size = length(file);
    long error = -ERR_NOENT;
    for (;;) {
        const char *end = path;
        while (*end && *end != ':')
            end++;
        unsigned directory_size = (unsigned)(end - path);
        if (directory_size + file_size + 2 <= sizeof(candidate)) {
            unsigned offset = 0;
            while (offset < directory_size) {
                candidate[offset] = path[offset];
                offset++;
            }
            if (directory_size)
                candidate[offset++] = '/';
            for (unsigned index = 0; index <= file_size; index++)
                candidate[offset + index] = file[index];
            long result = invoke(SYS_EXECVE, (long)candidate, (long)command, (long)environment);
            if (result != -ERR_NOENT && result != -ERR_NOTDIR)
                error = result;
        }
        if (!*end)
            return error;
        path = end + 1;
    }
}

/* Initial stack is argc followed by argv and its terminating null. */
__attribute__((used, noreturn)) static void oci_start(const long *stack)
{
    unsigned argc = (unsigned)stack[0];
    char **argv = (char **)(stack + 1);
    if (argc < 8)
        fail("Missing OCI process arguments.\n", 125);

    unsigned uid = id(argv[1]), gid = id(argv[2]), groups = id(argv[4]), variables = id(argv[5]);
    if (groups > argc - 8 || variables > argc - 8 - groups)
        fail("Invalid OCI process argument count.\n", 125);
    unsigned group_ids[groups + 1];
    for (unsigned index = 0; index < groups; index++)
        group_ids[index] = id(argv[6 + index]);

    char **environment = argv + 6 + groups;
    char **command = environment + variables + 1;
    environment[variables] = (char *)0;
    if (invoke(SYS_SETGROUPS, groups, (long)group_ids, 0) ||
        invoke(SYS_SETGID, gid, 0, 0) || invoke(SYS_SETUID, uid, 0, 0))
        fail("Could not apply OCI process user or groups.\n", 125);
    if (invoke(SYS_CHDIR, (long)argv[3], 0, 0))
        fail("Could not enter OCI process working directory.\n", 125);

    long error = execute(command, environment);
    if (error == -ERR_NOENT || error == -ERR_NOTDIR)
        fail("Image executable or its interpreter was not found.\n", 127);
    fail("Image executable could not be started.\n", 126);
}

__attribute__((naked, noreturn)) void _start(void)
{
    __asm__ volatile("mov x0, sp\n"
                     "b oci_start");
}
