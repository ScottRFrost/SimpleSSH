namespace SimpleSSH.Core.Models;

/// <summary>
/// Connection lifecycle states for SSH, SFTP, and local PTY sessions.
/// </summary>
public enum SessionState
{
    Disconnected,
    Connecting,
    Connected,
    Error
}
