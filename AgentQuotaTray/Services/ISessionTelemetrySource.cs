using AgentQuotaTray.Models;

namespace AgentQuotaTray.Services;

public interface ISessionTelemetrySource
{
    AiProvider Provider { get; }
    string WatchRoot { get; }
    IReadOnlyList<string> WatchRoots => [WatchRoot];
    IReadOnlyList<SessionTelemetryLog> ReadSessions();
}

