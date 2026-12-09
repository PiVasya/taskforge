#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdlib.h>
#include <sys/prctl.h>
#include <sys/resource.h>
#include <sys/wait.h>
#include <unistd.h>

// Trusted supervisor: the submitted process never returns these protocol
// codes directly. Do not infer a Linux signal from an arbitrary exit(137).
// Keep in sync with ProcessTermination.cs.
enum {
    CPU_LIMIT = 200, KILLED = 201, INTERRUPTED = 202, SEGFAULT = 203,
    ARITHMETIC = 204, ILLEGAL = 205, ABORTED = 206, BAD_SYSCALL = 207,
    FILE_LIMIT = 208, UNKNOWN_SIGNAL = 209, UNAVAILABLE = 210,
    NONZERO = 211
};

static long long cpu_ms(const struct rusage *usage)
{
    return ((long long)usage->ru_utime.tv_sec + usage->ru_stime.tv_sec) * 1000
        + (usage->ru_utime.tv_usec + usage->ru_stime.tv_usec) / 1000;
}

static int classify(int status, const struct rusage *usage, long cpu_seconds)
{
    if (WIFEXITED(status)) {
        int code = WEXITSTATUS(status);
        // 128..255 are reserved for the shell/supervisor, not the student.
        return code < 128 ? code : NONZERO;
    }
    if (!WIFSIGNALED(status)) return UNAVAILABLE;
    switch (WTERMSIG(status)) {
    case SIGXCPU: return CPU_LIMIT;
    case SIGKILL:
        // Equal soft/hard RLIMIT_CPU delivers SIGKILL, not SIGXCPU.
        // Only classify it as CPU exhaustion near the kernel-accounted budget.
        // wait4 and the CPU limit clock may differ; this does not change RLIMIT_CPU.
        return cpu_ms(usage) >= cpu_seconds * 1000 - 100 ? CPU_LIMIT : KILLED;
    case SIGINT: return INTERRUPTED;
    case SIGSEGV: return SEGFAULT;
    case SIGFPE: return ARITHMETIC;
    case SIGILL: return ILLEGAL;
    case SIGABRT: return ABORTED;
    case SIGSYS: return BAD_SYSCALL;
    case SIGXFSZ: return FILE_LIMIT;
    default: return UNKNOWN_SIGNAL;
    }
}

static void child_failure(int fd)
{
    const char failed = '1';
    ssize_t written = write(fd, &failed, 1);
    (void)written;
    _exit(1);
}

int main(int argc, char **argv)
{
    // argv[1] is the trusted preload path, argv[2...] the trusted runtime
    // invocation. Apply preload ONLY after fork, to the submitted child.
    if (argc < 3 || prctl(PR_SET_DUMPABLE, 0, 0, 0, 0) != 0) return UNAVAILABLE;
    const char *raw = getenv("TASKFORGE_LIMIT_CPU_SECONDS");
    char *end = NULL;
    errno = 0;
    long cpu_seconds = raw ? strtol(raw, &end, 10) : 0;
    if (!raw || errno || end == raw || *end || cpu_seconds < 1 || cpu_seconds > 120)
        return UNAVAILABLE;

    // Keep the supervisor alive when the PTY delivers Ctrl+C to its foreground
    // process group. The actual program receives the default signal action.
    if (signal(SIGINT, SIG_IGN) == SIG_ERR || signal(SIGQUIT, SIG_IGN) == SIG_ERR)
        return UNAVAILABLE;
    int failure[2];
    if (pipe2(failure, O_CLOEXEC) != 0) return UNAVAILABLE;
    pid_t supervisor = getpid();
    pid_t child = fork();
    if (child < 0) return UNAVAILABLE;
    if (child == 0) {
        close(failure[0]);
        if (prctl(PR_SET_PDEATHSIG, SIGKILL, 0, 0, 0) != 0 || getppid() != supervisor ||
            signal(SIGINT, SIG_DFL) == SIG_ERR || signal(SIGQUIT, SIG_DFL) == SIG_ERR ||
            setenv("LD_PRELOAD", argv[1], 1) != 0)
            child_failure(failure[1]);
        execvp(argv[2], &argv[2]);
        child_failure(failure[1]);
    }
    close(failure[1]);
    int status;
    struct rusage usage;
    pid_t reaped;
    do { reaped = wait4(child, &status, 0, &usage); } while (reaped < 0 && errno == EINTR);
    if (reaped != child) return UNAVAILABLE;
    char failed;
    ssize_t count;
    do { count = read(failure[0], &failed, 1); } while (count < 0 && errno == EINTR);
    close(failure[0]);
    if (count != 0) return UNAVAILABLE;
    return classify(status, &usage, cpu_seconds);
}
