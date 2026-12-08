namespace SimpleSSH.Core.Services;

/// <summary>
/// Resolves platform-appropriate default local interactive shell commands and display names.
/// </summary>
public static class LocalShellDefaults
{
    public static string GetDefaultShellCommand()
    {
        if (OperatingSystem.IsWindows())
        {
            return "powershell.exe";
        }

        if (OperatingSystem.IsMacOS())
        {
            var envShell = Environment.GetEnvironmentVariable("SHELL");
            if (!string.IsNullOrWhiteSpace(envShell) && File.Exists(envShell))
            {
                return envShell;
            }

            if (File.Exists("/bin/zsh")) return "/bin/zsh";
            if (File.Exists("/bin/bash")) return "/bin/bash";
            return "/bin/sh";
        }

        if (OperatingSystem.IsLinux())
        {
            var envShell = Environment.GetEnvironmentVariable("SHELL");
            if (!string.IsNullOrWhiteSpace(envShell) && File.Exists(envShell))
            {
                return envShell;
            }

            string[] candidates = ["/bin/bash", "/usr/bin/bash", "/bin/zsh", "/usr/bin/zsh", "/bin/sh"];
            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return "/bin/sh";
        }

        return File.Exists("/system/bin/sh") ? "/system/bin/sh" : "sh";
    }

    public static string GetShellDisplayName(string? command)
    {
        var effective = string.IsNullOrWhiteSpace(command)
            ? GetDefaultShellCommand()
            : command.Trim();

        var fileName = Path.GetFileName(effective);
        return string.IsNullOrWhiteSpace(fileName) ? effective : fileName;
    }
}
