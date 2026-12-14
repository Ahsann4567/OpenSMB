using System.Text.Json;

namespace OpenSMB.Core.Ipc;

public static class PipeConstants
{
    public const string PipeName = "OpenSMB.Control.v1";
}

public static class PipeCommands
{
    public const string GetStatus = "GET_STATUS";
    public const string GetConfig = "GET_CONFIG";
    public const string SaveConfigAndReload = "SAVE_CONFIG_AND_RELOAD";
    public const string StartServer = "START_SERVER";
    public const string StopServer = "STOP_SERVER";
    public const string FreePort445 = "FREE_PORT_445";
    public const string RestoreWindowsSharing = "RESTORE_WINDOWS_SHARING";
    public const string DisconnectClient = "DISCONNECT_CLIENT";
    public const string UnbanIp = "UNBAN_IP";
    public const string UnbanAllIps = "UNBAN_ALL_IPS";
    public const string GetWindowsUsers = "GET_WINDOWS_USERS";
    public const string GetLogs = "GET_LOGS";
    public const string ExportBackup = "EXPORT_BACKUP";
    public const string ImportBackup = "IMPORT_BACKUP";
}

public sealed class BackupIpcPayload
{
    public string Passphrase { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
}

public sealed class PipeRequest
{
    public string Command { get; set; } = string.Empty;
    public string? PayloadJson { get; set; }
}

public sealed class PipeResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? PayloadJson { get; set; }

    public static PipeResponse Ok(object? payload = null, string message = "OK") => new()
    {
        Success = true,
        Message = message,
        PayloadJson = payload is null ? null : JsonSerializer.Serialize(payload)
    };

    public static PipeResponse Fail(string message) => new()
    {
        Success = false,
        Message = message
    };
}
