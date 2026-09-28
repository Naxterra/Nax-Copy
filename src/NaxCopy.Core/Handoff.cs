using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace NaxCopy.Core;

public sealed record HandoffRequest(CopyMode Mode, string Destination, IReadOnlyList<string> Sources)
{
    /// <summary>Sent by a second app instance started without files: the running one should show its window.</summary>
    public static HandoffRequest Activate { get; } = new(CopyMode.Copy, "", []);
}

/// <summary>
/// The named-pipe protocol between the Explorer handler (shellext/handler) and Nax-Copy. One pipe per logon session.
/// Frame: uint32 length, then magic "NXC1", uint32 mode (0 copy, 1 move), destination, uint32 count, sources;
/// strings are uint32 char count + UTF-16. The server answers one byte, 1 = accepted.
/// </summary>
public static class HandoffProtocol
{
    public const uint Magic = 0x3143584E;
    private const int MaxMessageBytes = 64 * 1024 * 1024;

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
        writer.Write(Magic);
        writer.Write(request.Mode == CopyMode.Move ? 1u : 0u);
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

        if (ReadUInt32(message) != Magic)
            throw new InvalidDataException("Not a Nax-Copy hand-off message.");
        var mode = ReadUInt32(message) == 1 ? CopyMode.Move : CopyMode.Copy;
        var destination = ReadString(message);
        var count = (int)ReadUInt32(message);
        var sources = new List<string>(Math.Min(count, 100_000));
        for (var i = 0; i < count; i++)
            sources.Add(ReadString(message));
        return new HandoffRequest(mode, destination, sources);
    }

    /// <summary>Client side, as the Explorer handler does it; used for forwarding from a second instance and in tests.</summary>
    public static async Task<bool> SendAsync(HandoffRequest request, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(timeoutSource.Token);
            await pipe.WriteAsync(Serialize(request), timeoutSource.Token);
            var ack = new byte[1];
            return await pipe.ReadAsync(ack, timeoutSource.Token) == 1 && ack[0] == 1;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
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
                try
                {
                    await pipe.WaitForConnectionAsync(_stop.Token);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    var request = await HandoffProtocol.ReadRequestAsync(pipe, timeout.Token);
                    var accepted = request is not null && _onRequest(request); // no sources = "show your window"
                    await pipe.WriteAsync(new[] { accepted ? (byte)1 : (byte)0 }, timeout.Token);
                    await pipe.FlushAsync(timeout.Token);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or ArgumentOutOfRangeException or OverflowException)
                {
                    // A broken or malformed client; the next one gets a fresh pipe.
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
