using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SystemVerilogLanguageServer;

/// <summary>
/// Writes LSP-framed JSON messages to <see cref="System.IO.Stream"/> using
/// the standard <c>Content-Length</c> header.
/// </summary>
/// <remarks>
/// <para>
/// <b>It serialises its own writes.</b> A session used to have exactly one
/// writer - the message loop - so a response and a notification could never
/// interleave. The live log tail (<c>rtl/log</c>, see
/// <c>LspHandler.StartLogPump</c>) is drained on a timer thread, so there are now
/// two. Two concurrent writes would interleave a header with another message's
/// body, and the client would read the rest of the session as garbage.
/// </para>
/// <para>
/// The guard belongs <b>here</b> rather than at the call sites: a caller cannot
/// forget it, and it covers the header and the body as one unit - which is
/// exactly the invariant that matters.
/// </para>
/// <para>
/// A <see cref="SemaphoreSlim"/> rather than a <c>lock</c> because
/// <see cref="WriteMessageAsync"/> awaits; awaiting inside a <c>lock</c> is a
/// compile error (and holding a thread while a socket drains would be worse).
/// </para>
/// </remarks>
public sealed class LspStreamWriter
{
    private readonly Stream _stream;
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Held for one whole message (header + body), so frames never interleave.
    /// </summary>
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public LspStreamWriter(Stream stream)
    {
        _stream = stream;
    }

    public async Task WriteMessageAsync(LspMessage message, CancellationToken cancellationToken)
    {
        string json = JsonSerializer.Serialize(message, s_jsonOptions);
        byte[] bytes = Encoding.UTF8.GetBytes(json);

        string header = $"Content-Length: {bytes.Length}\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
            await _stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }
}
