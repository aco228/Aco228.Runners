namespace Aco228.Runners.Models.Tasks;

public enum TaskRunMode
{
    // one schedule for the whole environment, any machine runs it, one at a time
    Shared = 0,
    // every machine keeps its own schedule
    PerMachine = 1,
    // only web servers run it, each with its own schedule
    WebOnly = 2,
}

public enum TaskRunResult
{
    None = 0,
    Success = 1,
    Error = 2,
    Timeout = 3,
    Retry = 4,
    Skipped = 5,
}
