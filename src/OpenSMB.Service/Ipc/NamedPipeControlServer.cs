using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenSMB.Core.Ipc;
using OpenSMB.Core.Models;
using OpenSMB.Core.Security;
using OpenSMB.Service.Engine;
using OpenSMB.Service.Logging;

namespace OpenSMB.Service.Ipc;

[SupportedOSPlatform("windows")]
public sealed class NamedPipeControlServer
{
    private readonly OpenSmbServerEngine _engine;
    private readonly Port445Manager _port445Manager;
    private readonly InMemoryLogBuffer _logBuffer;
    private readonly ILogger<NamedPipeControlServer> _logger;

    public NamedPipeControlServer(
        OpenSmbServerEngine engine,
        Port445Manager port445Manager,
        InMemoryLogBuffer logBuffer,
        ILogger<NamedPipeControlServer> logger)
    {
        _engine = engine;
        _port445Manager = port445Manager;
        _logBuffer = logBuffer;
        _logger = logger;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Named Pipe control server listening on \\\\.\\pipe\\{PipeName}", PipeConstants.PipeName);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var pipeSecurity = new PipeSecurity();
                pipeSecurity.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
                pipeSecurity.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));

                await using var server = NamedPipeServerStreamAcl.Create(
                    PipeConstants.PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 65536,
                    outBufferSize: 65536,
                    pipeSecurity);

                await server.WaitForConnectionAsync(cancellationToken);
                await HandleClientAsync(server, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Named Pipe control loop error.");
                await Task.Delay(500, cancellationToken);
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
        await using var writer = new StreamWriter(server, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };

        var line = await reader.ReadLineAsync(ct);
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        PipeResponse response;
        try
        {
            var request = JsonSerializer.Deserialize<PipeRequest>(line);
            response = request is null
                ? PipeResponse.Fail("Invalid request.")
                : Dispatch(request);
        }
        catch (Exception ex)
        {
            response = PipeResponse.Fail(ex.Message);
        }

        await writer.WriteLineAsync(JsonSerializer.Serialize(response));
    }

    private PipeResponse Dispatch(PipeRequest request)
    {
        switch (request.Command)
        {
            case PipeCommands.GetStatus:
                return PipeResponse.Ok(_engine.GetStatus());

            case PipeCommands.GetConfig:
                return PipeResponse.Ok(ConfigStore.SanitizeForClient(_engine.GetConfig()));

            case PipeCommands.SaveConfigAndReload:
                if (string.IsNullOrWhiteSpace(request.PayloadJson))
                    return PipeResponse.Fail("Missing config payload.");
                var cfg = JsonSerializer.Deserialize<AppConfig>(request.PayloadJson);
                if (cfg is null)
                    return PipeResponse.Fail("Could not parse config.");
                var reload = _engine.SaveConfigAndReload(cfg);
                return reload.Success ? PipeResponse.Ok(_engine.GetStatus(), reload.Message) : PipeResponse.Fail(reload.Message);

            case PipeCommands.StartServer:
                var start = _engine.Start();
                return start.Success ? PipeResponse.Ok(_engine.GetStatus(), start.Message) : PipeResponse.Fail(start.Message);

            case PipeCommands.StopServer:
                var stop = _engine.Stop();
                return stop.Success ? PipeResponse.Ok(_engine.GetStatus(), stop.Message) : PipeResponse.Fail(stop.Message);

            case PipeCommands.FreePort445:
                var wasRunning = _engine.IsRunning;
                var currentPortState = _port445Manager.InspectPort445(ConfigStore.FixedSmbPort);
                bool ownedBySelf = wasRunning && currentPortState.OwningPid == Environment.ProcessId;

                if (wasRunning && !ownedBySelf)
                {
                    _engine.Stop();
                }

                var freed = _port445Manager.FreePort445(ConfigStore.FixedSmbPort);
                if (ownedBySelf)
                {
                    return freed.Success ? PipeResponse.Ok(freed.State, freed.Message) : PipeResponse.Fail(freed.Message);
                }

                if (freed.Success && wasRunning)
                {
                    var restarted = _engine.Start();
                    var msg = restarted.Success
                        ? $"{freed.Message} OpenSMB server resumed."
                        : $"{freed.Message} (Server could not restart: {restarted.Message})";
                    return PipeResponse.Ok(freed.State, msg);
                }

                return freed.Success ? PipeResponse.Ok(freed.State, freed.Message) : PipeResponse.Fail(freed.Message);

            case PipeCommands.RestoreWindowsSharing:
                _engine.Stop();
                var restored = _port445Manager.RestoreWindowsSharing();
                return restored.Success ? PipeResponse.Ok(restored.State, restored.Message) : PipeResponse.Fail(restored.Message);

            case PipeCommands.DisconnectClient:
                if (string.IsNullOrWhiteSpace(request.PayloadJson))
                    return PipeResponse.Fail("Missing client endpoint.");
                var endpoint = JsonSerializer.Deserialize<string>(request.PayloadJson) ?? request.PayloadJson;
                var disc = _engine.DisconnectClient(endpoint);
                return disc.Success ? PipeResponse.Ok(_engine.GetStatus(), disc.Message) : PipeResponse.Fail(disc.Message);

            case PipeCommands.UnbanIp:
                if (string.IsNullOrWhiteSpace(request.PayloadJson))
                    return PipeResponse.Fail("Missing IP address.");
                var unbanIp = JsonSerializer.Deserialize<string>(request.PayloadJson) ?? request.PayloadJson;
                var unbanRes = _engine.UnbanIp(unbanIp);
                return unbanRes.Success ? PipeResponse.Ok(_engine.GetStatus(), unbanRes.Message) : PipeResponse.Fail(unbanRes.Message);

            case PipeCommands.UnbanAllIps:
                var unbanAllRes = _engine.UnbanAllIps();
                return unbanAllRes.Success ? PipeResponse.Ok(_engine.GetStatus(), unbanAllRes.Message) : PipeResponse.Fail(unbanAllRes.Message);

            case PipeCommands.GetWindowsUsers:
                return PipeResponse.Ok(WindowsAccountEnumerator.GetEnabledLocalAccounts());

            case PipeCommands.GetLogs:
                return PipeResponse.Ok(_logBuffer.GetRecentLines());

            case PipeCommands.ExportBackup:
                if (string.IsNullOrWhiteSpace(request.PayloadJson))
                    return PipeResponse.Fail("Missing backup passphrase.");
                var expReq = JsonSerializer.Deserialize<BackupIpcPayload>(request.PayloadJson);
                if (expReq is null)
                    return PipeResponse.Fail("Invalid backup request.");
                var exp = _engine.ExportEncryptedBackup(expReq.Passphrase);
                return exp.Success ? PipeResponse.Ok(exp.BackupJson, exp.Message) : PipeResponse.Fail(exp.Message);

            case PipeCommands.ImportBackup:
                if (string.IsNullOrWhiteSpace(request.PayloadJson))
                    return PipeResponse.Fail("Missing backup payload.");
                var impReq = JsonSerializer.Deserialize<BackupIpcPayload>(request.PayloadJson);
                if (impReq is null)
                    return PipeResponse.Fail("Invalid backup payload.");
                var imp = _engine.ImportEncryptedBackup(impReq.Content, impReq.Passphrase);
                return imp.Success ? PipeResponse.Ok(_engine.GetStatus(), imp.Message) : PipeResponse.Fail(imp.Message);

            default:
                return PipeResponse.Fail($"Unknown command: {request.Command}");
        }
    }
}
