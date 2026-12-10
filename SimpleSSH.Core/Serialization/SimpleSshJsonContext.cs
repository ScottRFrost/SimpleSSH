using System.Text.Json.Serialization;
using SimpleSSH.Core.Models;

namespace SimpleSSH.Core.Serialization;

/// <summary>
/// Source-generated <see cref="System.Text.Json.Serialization.JsonSerializerContext"/> for NativeAOT-compatible JSON serialization.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(List<SshConnectionProfile>))]
[JsonSerializable(typeof(List<SshPortForwardRule>))]
[JsonSerializable(typeof(EncryptedProfileEnvelope))]
[JsonSerializable(typeof(ManagedSshKey))]
[JsonSerializable(typeof(List<ManagedSshKey>))]
[JsonSerializable(typeof(ProfileStorageDocument))]
[JsonSerializable(typeof(ConnectionExportDocument))]
[JsonSerializable(typeof(ManagedSshKeyBaselineEntry))]
[JsonSerializable(typeof(List<ManagedSshKeyBaselineEntry>))]
[JsonSerializable(typeof(ProfileSyncBaselineDocument))]
public partial class SimpleSshJsonContext : JsonSerializerContext
{
}
