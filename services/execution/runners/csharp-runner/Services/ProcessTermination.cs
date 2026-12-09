namespace Runner.Services;

// Protocol from the trusted native wait4 supervisor, not from student output.
internal static class ProcessTermination
{
    internal const string SupervisorPath = "/app/taskforge-process-status";

    internal static (string Reason, int? ExitCode) Decode(int supervisorCode) => supervisorCode switch
    {
        0 => ("completed", 0),
        126 => ("policy_error", 126),
        200 => ("cpu_limit", null),
        201 => ("killed", 137),
        202 => ("interrupted", 130),
        203 => ("segmentation_fault", 139),
        204 => ("arithmetic_fault", 136),
        205 => ("illegal_instruction", 132),
        206 => ("aborted", 134),
        207 => ("bad_system_call", 159),
        208 => ("file_size_limit", 153),
        209 => ("signal", null),
        210 => ("judge_unavailable", null),
        211 => ("runtime_error", null),
        >= 1 and < 128 => ("runtime_error", supervisorCode),
        _ => ("killed", null)
    };

    internal static string Diagnostic(string reason) => reason switch
    {
        "cpu_limit" => "CPU time limit exceeded.",
        "killed" => "Process forcibly terminated; cause unknown.",
        "interrupted" => "Process interrupted (SIGINT).",
        "segmentation_fault" => "Segmentation fault (SIGSEGV).",
        "arithmetic_fault" => "Arithmetic fault (SIGFPE).",
        "illegal_instruction" => "Illegal instruction (SIGILL).",
        "aborted" => "Program aborted (SIGABRT).",
        "bad_system_call" => "Disallowed system call (SIGSYS).",
        "file_size_limit" => "File size limit exceeded (SIGXFSZ).",
        "signal" => "Process terminated by a system signal.",
        "judge_unavailable" => "Runner process resources are temporarily unavailable.",
        _ => "Execution failed."
    };
}
