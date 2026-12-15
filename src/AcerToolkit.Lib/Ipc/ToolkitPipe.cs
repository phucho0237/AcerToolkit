// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later.
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Serialization;
using AcerToolkit.Lib.Hardware.Boot;
using Microsoft.Win32;
using StreamJsonRpc;

namespace AcerToolkit.Lib.Ipc;

/// <summary>The named pipe between the Acer Toolkit service and the app (JSON-RPC over StreamJsonRpc), as OpenSense's.</summary>
public static class ToolkitPipe
{
    public const string Name = "AcerToolkit";

    /// <summary>The Windows service, as Setup registers it.</summary>
    public const string ServiceName = "AcerToolkit";

    /// <summary>Raised whenever <see cref="IToolkitService"/> changes incompatibly; app and service must agree.</summary>
    public const int ProtocolVersion = 1;

    /// <summary>
    /// The largest message the service reads from a client: the largest boot logo (<see cref="BootLogoRules.MaxBytes"/>)
    /// in base64, with room for the rest of the request. Anything larger closes that client's connection.
    /// </summary>
    public const long MaxRequestBytes = (BootLogoRules.MaxBytes + 2) / 3 * 4 + 1024 * 1024;

    /// <summary>The service is registered on this PC (Setup's copy, not the portable zip).</summary>
    public static bool IsServiceInstalled
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}");
            return key is not null;
        }
    }

    /// <summary>A JSON-RPC connection over <paramref name="stream"/>; the caller adds targets or proxies and starts listening.</summary>
    public static JsonRpc CreateRpc(Stream stream)
    {
        var formatter = new SystemTextJsonFormatter();
        formatter.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        return new JsonRpc(new HeaderDelimitedMessageHandler(stream, formatter));
    }

    /// <summary>Connects to the running service. Null when nothing answers within <paramref name="timeout"/>.</summary>
    /// <exception cref="UnauthorizedAccessException">The pipe exists but the service didn't create it.</exception>
    public static async Task<ToolkitConnection?> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var pipe = new NamedPipeClientStream(".", Name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        if (!IsTrustedServer(pipe))
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new UnauthorizedAccessException($@"\\.\pipe\{Name} was not created by the Acer Toolkit service. Another program may be posing as it.");
        }

        var rpc = CreateRpc(pipe);
        var service = rpc.Attach<IToolkitService>();
        rpc.StartListening();
        return new ToolkitConnection(rpc, service);
    }

    /// <summary>
    /// The service creates the pipe owned by LocalSystem, which no other program can do without being SYSTEM itself, so a
    /// program that created the pipe first cannot pose as the service to the app.
    /// </summary>
    private static bool IsTrustedServer(NamedPipeClientStream pipe) =>
        pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner &&
        owner.IsWellKnown(WellKnownSidType.LocalSystemSid);

    /// <summary>Owned by LocalSystem; signed-in users may talk over it (but not add instances or change it); no network access.</summary>
    internal static PipeSecurity Security()
    {
        var security = new PipeSecurity();
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)); // what clients check
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return security;
    }
}

/// <summary>A client's open connection to the engine.</summary>
public sealed class ToolkitConnection(JsonRpc rpc, IToolkitService service) : IDisposable
{
    public IToolkitService Service { get; } = service;

    /// <summary>Completes when the connection ends (the service stopped, or <see cref="Dispose"/>).</summary>
    public Task Completion => rpc.Completion;

    public void Dispose() => rpc.Dispose();
}

/// <summary>
/// Serves <see cref="IToolkitService"/> on the pipe, from the service (LocalSystem), to any number of clients. Signed-in
/// users may connect; network access is denied.
/// </summary>
public sealed class PipeServer(IToolkitService engine)
{
    /// <summary>Accepts clients until <paramref name="cancellationToken"/> is cancelled, then disconnects them.</summary>
    /// <exception cref="UnauthorizedAccessException">Another process already owns the pipe name.</exception>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var clients = new List<Task>();
        var first = true;
        while (!cancellationToken.IsCancellationRequested)
        {
            // FirstPipeInstance: fail rather than share the name with a pipe someone else created first.
            var pipe = NamedPipeServerStreamAcl.Create(ToolkitPipe.Name, PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None),
                inBufferSize: 0, outBufferSize: 0, ToolkitPipe.Security());
            first = false;

            try
            {
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                break;
            }

            clients.RemoveAll(c => c.IsCompleted);
            clients.Add(ServeAsync(pipe, cancellationToken));
        }
        await Task.WhenAll(clients).ConfigureAwait(false);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        await using (pipe.ConfigureAwait(false))
        {
            // A client can't make the service buffer an endless message: over the limit, its connection closes.
            using var rpc = ToolkitPipe.CreateRpc(new MessageSizeLimitStream(pipe, ToolkitPipe.MaxRequestBytes));
            // Only the interface is callable; the engine's other public members stay with the host.
            rpc.AddLocalRpcTarget<IToolkitService>(engine, new JsonRpcTargetOptions { NotifyClientOfEvents = true, DisposeOnDisconnect = false });
            rpc.StartListening();
            Log.Write("Pipe: a client connected");
            using (cancellationToken.Register(rpc.Dispose))
            {
                try
                {
                    await rpc.Completion.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.Write("Pipe: a client's connection failed", ex);
                }
            }
            Log.Write("Pipe: a client disconnected");
        }
    }
}
