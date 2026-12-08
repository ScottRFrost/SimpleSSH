namespace SimpleSSH.Core.Models;

/// <summary>
/// Portable single-connection export envelope with optional saved SSH keypair.
/// </summary>
public sealed class ConnectionExportDocument
{
    public string Format { get; set; } = "SimpleSSH.ConnectionExport";

    public int SchemaVersion { get; set; } = 1;

    public DateTimeOffset ExportedAt { get; set; } = DateTimeOffset.UtcNow;

    public SshConnectionProfile Profile { get; set; } = new();

    public ManagedSshKey? IncludedSshKey { get; set; }
}
