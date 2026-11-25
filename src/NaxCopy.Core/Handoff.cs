using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace NaxCopy.Core;

public sealed record HandoffRequest(CopyMode Mode, string Destination, IReadOnlyList<string> Sources)
{
    /// <summary>
    /// Delete only: Nax-Copy asks before deleting. Set for "Delete with Nax-Copy" from the context menu (mode 3);
    /// a delete from the copy hook comes after Explorer's own question and doesn't ask again (mode 2).
    /// </summary>
    public bool Confirm { get; init; }

    /// <summary>
    /// Delete only: set for "Empty Recycle Bin with Nax-Copy" (mode 4); enumerates local Recycle Bins in Nax-Copy.
    /// </summary>
    public bool EmptyRecycleBin { get; init; }

    /// <summary>Sent by a second app instance started without files: the running one should show its window.</summary>
    public static HandoffRequest Activate { get; } = new(CopyMode.Copy, "", []);

    /// <summary>
    /// The client confirms with one more byte that it received the answer (mode flag 0x100). Clients up to 0.1.13 and
    /// DiskLoom don't; servers up to 0.1.13 refuse the flag, and the client's caller then does the work itself.
    /// </summary>
    public bool ConfirmsAnswer { get; init; }

    /// <summary>
    /// Server side: true once the client has the answer "accepted" (and, if it confirms, has confirmed it). False
    /// when it gave up before, for example because the answer came after its timeout: Explorer then does the work
    /// itself, and Nax-Copy must not do it as well (review 2026-10-28).
    /// </summary>
    public Task<bool> Delivered { get; init; } = Task.FromResult(true);
}

/// <summary>
/// The named-pipe protocol between the Explorer handler (shellext/handler) and Nax-Copy. One pipe per logon session.
/// Frame: uint32 length, then magic, uint32 mode, destination, uint32 count, sources; strings are uint32 char count +
/// UTF-16. The server answers one byte, 1 = accepted. Magic "NXC1" carries mode 0 copy or 1 move; "NXC2" carries mode
/// 2 delete or 3 delete-after-asking. Delete has its own magic because Nax-Copy 0.1.5 and older read every mode but 1 as
/// a copy and must refuse it. Mode 2 comes from the copy hook (Explorer's permanent delete, already confirmed); its
/// destination is the folder to remove once empty, or "". Mode 3 comes from the "Delete with Nax-Copy" menu entry
/// (files and folders, Nax-Copy asks first); versions before 0.1.12 refuse it.
/// </summary>
public static class HandoffProtocol
{
    public const uint Magic = 0x3143584E;       // "NXC1"
    public const uint MagicDelete = 0x3243584E; // "NXC2"
    private const int MaxMessageBytes = 64 * 1024 * 1024;

    /// <summary>Mode flag: the client sends one more byte (1) once it has read the answer, see <see cref="HandoffRequest.ConfirmsAnswer"/>.</summary>
    public const uint ConfirmsAnswerFlag = 0x100;

    /// <summary>
    /// NaxCopy-&lt;session&gt;, as the Explorer handler builds it. NAXCOPY_PIPE_SUFFIX (development only) gives a test
    /// instance its own pipe, so it runs next to the installed Nax-Copy instead of handing everything to it.
    /// </summary>
    public static string PipeName { get; } =
        $"NaxCopy-{System.Diagnostics.Process.GetCurrentProcess().SessionId}{Environment.GetEnvironmentVariable("NAXCOPY_PIPE_SUFFIX")}";

    public static byte[] Serialize(HandoffRequest request)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.Unicode);
        writer.Write(0u); // length, patched below
        writer.Write(request.Mode == CopyMode.Delete ? MagicDelete : Magic);
        var wireMode = request.Mode == CopyMode.Delete
            ? (request.EmptyRecycleBin ? 4u : request.Confirm ? 3u : 2u)
            : (uint)request.Mode;
        writer.Write(wireMode | (request.ConfirmsAnswer ? ConfirmsAnswerFlag : 0u));
        WriteString(writer, request.Destination);
        writer.Write((uint)request.Sources.Count);
        foreach (var source in request.Sources)
            WriteString(writer, source);
        var bytes = stream.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)(bytes.Length - 4));
        return bytes;
    }

    public static HandoffRequest Parse(ReadOnlySpan<byte> message)
    {
        var offset = 0;
        uint ReadUInt32(ReadOnlySpan<byte> m)
        {
            var value = BinaryPrimitives.ReadUInt32LittleEndian(m[offset..]);
            offset += 4;
            return value;
        }
        string ReadString(ReadOnlySpan<byte> m)
        {
            var chars = (int)ReadUInt32(m);
            var text = Encoding.Unicode.GetString(m.Slice(offset, checked(chars * 2)));
            offset += chars * 2;
            return text;
        }

        var magic = ReadUInt32(message);
        if (magic is not (Magic or MagicDelete))
            throw new InvalidDataException("Not a Nax-Copy hand-off message.");
        var flaggedMode = ReadUInt32(message);
        var rawMode = flaggedMode & ~ConfirmsAnswerFlag;
        var mode = (magic, rawMode) switch
        {
            (Magic, 0) => CopyMode.Copy,
            (Magic, 1) => CopyMode.Move,
            (MagicDelete, 2 or 3 or 4) => CopyMode.Delete,
            var (_, other) => throw new InvalidDataException($"Hand-off mode {other} doesn't match the message type."),
        };
        var destination = ReadString(message);
        var count = (int)ReadUInt32(message);
        var sources = new List<string>(Math.Min(count, 100_000));
        for (var i = 0; i < count; i++)
            sources.Add(ReadString(message));
        return new HandoffRequest(mode, destination, sources)
        {
            Confirm = rawMode is 3 or 4,
            EmptyRecycleBin = rawMode == 4,
            ConfirmsAnswer = (flaggedMode & ConfirmsAnswerFlag) != 0,
        };
    }

    /// <summary>
    /// Client side, as the Explorer handler does it; used for forwarding from a second instance and in tests. The
    /// server may identify the caller but not act as it (review 2026-10-27), and nothing is sent unless the server
    /// runs as the same user: another account could create the pipe name first and read the paths.
    /// </summary>
    public static async Task<bool> SendAsync(HandoffRequest request, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            // A Nax-Copy up to 0.1.13 (still running after an update) doesn't know the confirmation and closes the pipe
            // without an answer; it then gets the request once more in the old form (review 2026-10-28).
            return await SendOnceAsync(request, confirm: true, timeoutSource.Token) ?? await SendOnceAsync(request, confirm: false, timeoutSource.Token) == true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>True when accepted, false when refused, null when the server closed without any answer.</summary>
    private static async Task<bool?> SendOnceAsync(HandoffRequest request, bool confirm, CancellationToken cancellationToken)
    {
        await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(cancellationToken);
        if (!ServerIsCurrentUser(pipe))
            return false;
        await pipe.WriteAsync(Serialize(request with { ConfirmsAnswer = confirm }), cancellationToken);
        var ack = new byte[1];
        if (await pipe.ReadAsync(ack, cancellationToken) != 1)
            return null;
        if (ack[0] != 1)
            return false;
        if (confirm)
        {
            // "I have the answer": only now may the server act on the request.
            await pipe.WriteAsync(new byte[] { 1 }, cancellationToken);
            await pipe.FlushAsync(cancellationToken);
        }
        return true;
    }

    internal static bool ServerIsCurrentUser(NamedPipeClientStream pipe)
    {
        if (!Native.Win32.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var processId))
            return false;
        using var process = Native.Win32.OpenProcess(Native.Win32.ProcessQueryLimitedInformation, false, processId);
        if (process.IsInvalid || !Native.Win32.OpenProcessToken(process, 0x0008 /* TOKEN_QUERY */, out var token))
            return false;
        using (token)
        {
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            using var current = WindowsIdentity.GetCurrent();
            return identity.User is { } user && user == current.User;
        }
    }

    internal static async Task<HandoffRequest?> ReadRequestAsync(Stream pipe, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length is < 16 or > MaxMessageBytes) // magic, mode, destination length, count
            return null;
        var message = new byte[length];
        await pipe.ReadExactlyAsync(message, cancellationToken);
        return Parse(message);
    }

    private static void WriteString(BinaryWriter writer, string text)
    {
        writer.Write((uint)text.Length);
        writer.Write(Encoding.Unicode.GetBytes(text));
    }
}

/// <summary>
/// Listens on the session's hand-off pipe. Creating it fails when another Nax-Copy already listens,
/// which doubles as the single-instance check. Only the current user can connect.
/// </summary>
public sealed class HandoffServer : IAsyncDisposable
{
    private const int Listeners = 4;
    private readonly Func<HandoffRequest, bool> _onRequest;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _loops = [];
    private NamedPipeServerStream? _first;

    private HandoffServer(Func<HandoffRequest, bool> onRequest, NamedPipeServerStream first)
    {
        _onRequest = onRequest;
        _first = first;
    }

    /// <summary>Starts the server, or returns null when another instance already owns the pipe.</summary>
    public static HandoffServer? TryStart(Func<HandoffRequest, bool> onRequest)
    {
        NamedPipeServerStream first;
        try
        {
            first = CreatePipe(firstInstance: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var server = new HandoffServer(onRequest, first);
        for (var i = 0; i < Listeners; i++)
            server._loops.Add(Task.Run(server.ListenAsync));
        return server;
    }

    private async Task ListenAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            lock (_loops)
            {
                pipe = _first ?? CreatePipe(firstInstance: false);
                _first = null;
            }

            await using (pipe)
            {
                // Whether the client got the answer. The app acts on an accepted request only once this is true, so a
                // client that gave up waiting (and lets Explorer do the work) never gets the work done twice.
                var delivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    await pipe.WaitForConnectionAsync(_stop.Token);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    var request = await HandoffProtocol.ReadRequestAsync(pipe, timeout.Token);
                    var accepted = request is not null && _onRequest(request with { Delivered = delivered.Task }); // no sources = "show your window"
                    await pipe.WriteAsync(new[] { accepted ? (byte)1 : (byte)0 }, timeout.Token);
                    await pipe.FlushAsync(timeout.Token);
                    if (accepted && request!.ConfirmsAnswer)
                    {
                        // The client sends its byte right after reading the answer; ten seconds is far more than that takes.
                        using var confirmTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                        confirmTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                        var confirm = new byte[1];
                        delivered.TrySetResult(await pipe.ReadAsync(confirm, confirmTimeout.Token) == 1 && confirm[0] == 1);
                    }
                    else
                    {
                        delivered.TrySetResult(accepted);
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or ArgumentOutOfRangeException or OverflowException)
                {
                    // A broken or malformed client; the next one gets a fresh pipe.
                }
                finally
                {
                    delivered.TrySetResult(false); // no answer reached the client
                }
            }
        }
    }

    private static NamedPipeServerStream CreatePipe(bool firstInstance)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        var options = PipeOptions.Asynchronous | (firstInstance ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(HandoffProtocol.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, options, 64 * 1024, 64 * 1024, security);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try
        {
            await Task.WhenAll(_loops);
        }
        catch (OperationCanceledException)
        {
        }
        _first?.Dispose();
        _stop.Dispose();
    }
}
