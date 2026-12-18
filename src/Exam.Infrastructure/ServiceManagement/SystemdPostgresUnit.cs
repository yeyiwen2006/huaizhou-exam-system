namespace Exam.Infrastructure.ServiceManagement;

/// <summary>PostgreSQL runs in the foreground and signals readiness to systemd before start completes.</summary>
internal static class SystemdPostgresUnit
{
    internal static string Render(string bin, string data, IEnumerable<string> arguments, bool recovery)
    {
        var user = Environment.UserName;
        if (user == "root" || string.IsNullOrWhiteSpace(user) || user.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-'))
            throw new InvalidOperationException("请用运行管理服务的非 root 专用账户生成数据库服务。");
        static string Quote(string value)
        {
            if (value.Any(char.IsControl)) throw new ArgumentException("systemd 参数不能包含控制字符。");
            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%").Replace("$", "$$") + "\"";
        }
        var command = new[] { Path.Combine(Path.GetFullPath(bin), "postgres"), "-D", data }.Concat(arguments);
        var unit = $"""
            [Unit]
            Description=Huaizhou PostgreSQL {(recovery ? "isolated recovery" : "database")}
            After=network-online.target

            [Service]
            Type=notify
            User={user}
            ExecStart={string.Join(' ', command.Select(Quote))}
            KillMode=mixed
            KillSignal=SIGINT
            TimeoutStartSec=120
            TimeoutStopSec=120
            SendSIGKILL=no
            UMask=0077
            """;
        return unit.ReplaceLineEndings("\n") + (recovery ? "\n" : "\n\n[Install]\nWantedBy=multi-user.target\n");
    }
}
