using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using OpenSMB.Core.Ipc;
using OpenSMB.Core.Models;

namespace OpenSMB.UI.Services;

public sealed class PipeControlClient
{
    public async Task<PipeResponse> SendCommandAsync(string command, object? payload = null, int timeoutMs = 4000)
    {
        try
        {
            await using var client = new NamedPipeClientStream(".", PipeConstants.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeoutMs);

            using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);
            await using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };

            var request = new PipeRequest
            {
                Command = command,
                PayloadJson = payload is null ? null : JsonSerializer.Serialize(payload)
            };

            await writer.WriteLineAsync(JsonSerializer.Serialize(request));
            var responseLine = await reader.ReadLineAsync();

            if (string.IsNullOrWhiteSpace(responseLine))
            {
                return PipeResponse.Fail("Empty response from OpenSMB.Service.");
            }

            return JsonSerializer.Deserialize<PipeResponse>(responseLine)
                   ?? PipeResponse.Fail("Invalid JSON response.");
        }
        catch (TimeoutException)
        {
            return PipeResponse.Fail("OpenSMB.Service is not running. Start OpenSMB.Service first.");
        }
        catch (Exception ex)
        {
            return PipeResponse.Fail($"IPC Error: {ex.Message}");
        }
    }

    public async Task<(bool Ok, ServerStatusDto? Status, string Message)> GetStatusAsync()
    {
        var resp = await SendCommandAsync(PipeCommands.GetStatus);
        if (!resp.Success || string.IsNullOrWhiteSpace(resp.PayloadJson))
            return (false, null, resp.Message);
        return (true, JsonSerializer.Deserialize<ServerStatusDto>(resp.PayloadJson), resp.Message);
    }

    public async Task<(bool Ok, AppConfig? Config, string Message)> GetConfigAsync()
    {
        var resp = await SendCommandAsync(PipeCommands.GetConfig);
        if (!resp.Success || string.IsNullOrWhiteSpace(resp.PayloadJson))
            return (false, null, resp.Message);
        return (true, JsonSerializer.Deserialize<AppConfig>(resp.PayloadJson), resp.Message);
    }

    public async Task<(bool Ok, List<string> Lines, string Message)> GetLogsAsync()
    {
        var resp = await SendCommandAsync(PipeCommands.GetLogs);
        if (!resp.Success || string.IsNullOrWhiteSpace(resp.PayloadJson))
            return (false, new List<string>(), resp.Message);
        var lines = JsonSerializer.Deserialize<List<string>>(resp.PayloadJson) ?? new List<string>();
        return (true, lines, resp.Message);
    }

    public Task<PipeResponse> DisconnectClientAsync(string clientEndPoint) =>
        SendCommandAsync(PipeCommands.DisconnectClient, clientEndPoint);

    public Task<PipeResponse> UnbanIpAsync(string ipAddress) =>
        SendCommandAsync(PipeCommands.UnbanIp, ipAddress);

    public Task<PipeResponse> UnbanAllIpsAsync() =>
        SendCommandAsync(PipeCommands.UnbanAllIps);

    public async Task<(bool Ok, List<WindowsAccountDto> Accounts, string Message)> GetWindowsUsersAsync()
    {
        var resp = await SendCommandAsync(PipeCommands.GetWindowsUsers, timeoutMs: 8000);
        if (!resp.Success || string.IsNullOrWhiteSpace(resp.PayloadJson))
            return (false, new List<WindowsAccountDto>(), resp.Message);
        var accounts = JsonSerializer.Deserialize<List<WindowsAccountDto>>(resp.PayloadJson) ?? new List<WindowsAccountDto>();
        return (true, accounts, resp.Message);
    }

    public async Task<(bool Ok, string BackupJson, string Message)> ExportBackupAsync(string passphrase)
    {
        var resp = await SendCommandAsync(PipeCommands.ExportBackup, new BackupIpcPayload { Passphrase = passphrase }, timeoutMs: 8000);
        if (!resp.Success || string.IsNullOrWhiteSpace(resp.PayloadJson))
            return (false, string.Empty, resp.Message);
        var content = JsonSerializer.Deserialize<string>(resp.PayloadJson) ?? string.Empty;
        return (true, content, resp.Message);
    }

    public Task<PipeResponse> ImportBackupAsync(string backupJson, string passphrase) =>
        SendCommandAsync(PipeCommands.ImportBackup, new BackupIpcPayload { Content = backupJson, Passphrase = passphrase }, timeoutMs: 10000);
}
