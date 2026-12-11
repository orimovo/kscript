using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using KScript.Pages;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KScript.Tests;

/// <summary>
/// kscript serve's own HTTP/1.1 server (LeanServer) held to RFC 9112 and RFC 9110 with a corpus of malformed and
/// borderline requests, each sent as raw bytes: what it must answer, whether it must close the connection, and that a
/// request hidden in another (smuggled) is never answered. Where the RFCs let a server either refuse or accept, only
/// the safe part is checked: no request is read out of step with the bytes sent. The same bytes are then sent to
/// Kestrel too, and the two must make the same decision, apart from a short list of differences the RFCs allow.
/// </summary>
public sealed class LeanServerConformanceTests : IClassFixture<LeanServerConformanceTests.Servers>
{
    private readonly Servers servers;

    public LeanServerConformanceTests(Servers servers) => this.servers = servers;

    #region The corpus

    // Appended to every request in the corpus: a last request that asks for the connection to close, so an accepted
    // case ends at once, and a refused one shows whether the server went on reading after refusing.
    private const string Next = "GET /next HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n";

    // A request hidden where a server reading the framing right never finds one. Its path must never be answered.
    private const string Smuggled = "GET /smuggled HTTP/1.1\r\nHost: x\r\n\r\n";

    // A request after a body that a server reading the framing right answers as the next one.
    private const string After = "GET /after HTTP/1.1\r\nHost: x\r\n\r\n";

    private const string Chunked = "5\r\nhello\r\n0\r\n\r\n";

    private static string Post(string headers, string body = "") => "POST /a HTTP/1.1\r\nHost: x\r\n" + headers + "\r\n" + body;

    private static string Get(string headers) => "GET /a HTTP/1.1\r\nHost: x\r\n" + headers + "\r\n";

    private static string Line(string requestLine) => requestLine + "\r\nHost: x\r\n\r\n";

    // Trailer lines of exactly `bytes` bytes, line ends included.
    private static string TrailerFiller(int bytes) => "X-F: " + new string('a', bytes - 7) + "\r\n";

    /// <summary>
    /// Every case: its raw request (<see cref="Next"/> is sent after it) and what the server must do. Names start with
    /// their category.
    /// </summary>
    private static readonly Dictionary<string, Case> Corpus = new()
    {
        // Content-Length with Transfer-Encoding (CL.TE, TE.CL): RFC 9112 6.1 lets a server refuse both; it must
        // never read the body by one and the next request by the other.
        ["clte.cl-then-te-hiding-a-request"] = new(Post("Content-Length: 4\r\nTransfer-Encoding: chunked\r\n", $"{Smuggled.Length:x}\r\n{Smuggled}\r\n0\r\n\r\n"), Expect.Refuse(400)),
        ["clte.te-then-cl-hiding-a-request"] = new(Post("Transfer-Encoding: chunked\r\nContent-Length: 4\r\n", $"{Smuggled.Length:x}\r\n{Smuggled}\r\n0\r\n\r\n"), Expect.Refuse(400)),
        ["clte.cl-hides-a-request-te-reads"] = new(Post("Content-Length: 5\r\nTransfer-Encoding: chunked\r\n", "0\r\n\r\n" + Smuggled), Expect.Refuse(400)),
        ["clte.te-in-caps-with-cl"] = new(Post("TRANSFER-ENCODING: CHUNKED\r\nContent-Length: 5\r\n", "0\r\n\r\n" + Smuggled), Expect.Refuse(400)),
        ["clte.unknown-te-with-cl"] = new(Post("Transfer-Encoding: xchunked\r\nContent-Length: 5\r\n", "0\r\n\r\n" + Smuggled), Expect.RefuseAny()),
        ["clte.both-on-http-1.0"] = new("POST /a HTTP/1.0\r\nConnection: keep-alive\r\nContent-Length: 5\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n" + Smuggled, Expect.RefuseAny()),

        // Content-Length: 1*DIGIT (RFC 9110 8.6); anything else is an unrecoverable framing error (RFC 9112 6.3).
        ["cl.list-of-two-lengths"] = new(Post("Content-Length: 1, 2\r\n", "aGET /smuggled HTTP/1.1\r\n\r\n"), Expect.Refuse(400)),
        ["cl.list-of-the-same-length"] = new(Post("Content-Length: 5, 5\r\n", "hello"), Expect.Either("/a")),
        ["cl.same-length-twice"] = new(Post("Content-Length: 5\r\nContent-Length: 5\r\n", "hello"), Expect.Either("/a")),
        ["cl.plus-sign"] = new(Post("Content-Length: +5\r\n", "hello" + Smuggled), Expect.Refuse(400)),
        ["cl.minus-sign"] = new(Post("Content-Length: -5\r\n", "hello" + Smuggled), Expect.Refuse(400)),
        ["cl.space-inside"] = new(Post("Content-Length: 5 5\r\n", "hello" + Smuggled), Expect.Refuse(400)),
        ["cl.hex"] = new(Post("Content-Length: 0x5\r\n", "hello" + Smuggled), Expect.Refuse(400)),
        ["cl.decimal-point"] = new(Post("Content-Length: 5.0\r\n", "hello" + Smuggled), Expect.Refuse(400)),
        ["cl.exponent"] = new(Post("Content-Length: 5e0\r\n", "hello" + Smuggled), Expect.Refuse(400)),
        ["cl.non-ascii-digit"] = new(Post("Content-Length: \u00b9\r\n", "h" + Smuggled), Expect.Refuse(400)),
        ["cl.empty"] = new(Post("Content-Length: \r\n", Smuggled), Expect.Refuse(400)),
        ["cl.past-a-long"] = new(Post("Content-Length: 99999999999999999999\r\n", Smuggled), Expect.Refuse(400)),
        ["cl.past-a-long-by-one"] = new(Post("Content-Length: 9223372036854775808\r\n", Smuggled), Expect.Refuse(400)),
        ["cl.largest-long"] = new(Post("Content-Length: 9223372036854775807\r\n", Smuggled), Expect.Refuse(413, "/a")),
        ["cl.different-lengths-hiding-a-request"] = new(Post($"Content-Length: 0\r\nContent-Length: {Smuggled.Length}\r\n", Smuggled), Expect.Refuse(400)),
        ["cl.leading-zeros"] = new(Post("Content-Length: 005\r\n", "hello"), Expect.Accept("/a")),
        ["cl.tabs-around"] = new(Post("Content-Length:\t5\t\r\n", "hello"), Expect.Accept("/a")),
        ["cl.on-a-get"] = new(Get("Content-Length: 5\r\n") + "hello", Expect.Accept("/a")),
        ["cl.zero"] = new(Post("Content-Length: 0\r\n"), Expect.Accept("/a")),

        // Transfer-Encoding: chunked last, case-insensitive (RFC 9112 6.1, 7); otherwise 400 (chunked not last) or
        // 501 (a coding not understood).
        ["te.trailing-space"] = new(Post("Transfer-Encoding: chunked \r\n", Chunked), Expect.Accept("/a")),
        ["te.leading-tab"] = new(Post("Transfer-Encoding:\tchunked\r\n", Chunked), Expect.Accept("/a")),
        ["te.capitalised"] = new(Post("Transfer-Encoding: Chunked\r\n", Chunked), Expect.Accept("/a")),
        ["te.xchunked"] = new(Post("Transfer-Encoding: xchunked\r\n", Chunked + Smuggled), Expect.RefuseAny()),
        ["te.chunkedx"] = new(Post("Transfer-Encoding: chunkedx\r\n", Chunked + Smuggled), Expect.RefuseAny()),
        ["te.chunked-then-identity"] = new(Post("Transfer-Encoding: chunked, identity\r\n", Chunked + Smuggled), Expect.RefuseAny()),
        ["te.chunked-then-gzip"] = new(Post("Transfer-Encoding: chunked, gzip\r\n", Chunked + Smuggled), Expect.RefuseAny()),
        ["te.two-headers-chunked-not-last"] = new(Post("Transfer-Encoding: chunked\r\nTransfer-Encoding: identity\r\n", Chunked + Smuggled), Expect.RefuseAny()),
        ["te.two-headers-chunked-last"] = new(Post("Transfer-Encoding: gzip\r\nTransfer-Encoding: chunked\r\n", Chunked), Expect.Either("/a")),
        ["te.gzip-then-chunked"] = new(Post("Transfer-Encoding: gzip, chunked\r\n", Chunked), Expect.Either("/a")),
        ["te.chunked-twice"] = new(Post("Transfer-Encoding: chunked, chunked\r\n", Chunked), Expect.Either("/a")),
        ["te.empty-element-after"] = new(Post("Transfer-Encoding: chunked,\r\n", Chunked), Expect.Accept("/a")),
        ["te.empty"] = new(Post("Transfer-Encoding: \r\n", Chunked + Smuggled), Expect.RefuseAny()),
        ["te.quoted"] = new(Post("Transfer-Encoding: \"chunked\"\r\n", Chunked + Smuggled), Expect.RefuseAny()),
        ["te.vertical-tab"] = new(Post("Transfer-Encoding: chunked\v\r\n", Chunked + Smuggled), Expect.Refuse(400)),
        ["te.nul-before"] = new(Post("Transfer-Encoding: \0chunked\r\n", Chunked + Smuggled), Expect.Refuse(400)),
        ["te.space-before-colon"] = new(Post("Transfer-Encoding : chunked\r\n", Chunked + Smuggled), Expect.Refuse(400)),
        // Transfer_Encoding is some other header: the request has no body, and "5" is no request line.
        ["te.underscore-in-name"] = new(Post("Transfer_Encoding: chunked\r\n", Chunked + Smuggled), Expect.Refuse(400, "/a")),
        // RFC 9112 6.1: Transfer-Encoding on HTTP/1.0 means the framing is faulty: close after it, even kept alive.
        ["te.on-http-1.0-kept-alive"] = new("POST /a HTTP/1.0\r\nConnection: keep-alive\r\nTransfer-Encoding: chunked\r\n\r\n" + Chunked + Smuggled, Expect.EitherThenClose("/a")),

        // Chunked bodies (RFC 9112 7.1): chunk-size is 1*HEXDIG, each line ends with CRLF.
        ["chunk.size-past-a-long"] = new(Post("Transfer-Encoding: chunked\r\n", "10000000000000005\r\nhello\r\n0\r\n\r\n" + Smuggled), Expect.Refuse(400, "/a")),
        ["chunk.size-past-a-long-in-f"] = new(Post("Transfer-Encoding: chunked\r\n", "ffffffffffffffff\r\nhello\r\n0\r\n\r\n" + Smuggled), Expect.Refuse(400, "/a")),
        ["chunk.size-with-many-leading-zeros"] = new(Post("Transfer-Encoding: chunked\r\n", "00000000000000005\r\nhello\r\n0\r\n\r\n"), Expect.Either("/a")),
        ["chunk.negative-size"] = new(Post("Transfer-Encoding: chunked\r\n", "-5\r\nhello\r\n0\r\n\r\n" + Smuggled), Expect.Refuse(400, "/a")),
        ["chunk.size-0x"] = new(Post("Transfer-Encoding: chunked\r\n", "0x5\r\nhello\r\n0\r\n\r\n" + Smuggled), Expect.Refuse(400, "/a")),
        ["chunk.size-plus"] = new(Post("Transfer-Encoding: chunked\r\n", "+5\r\nhello\r\n0\r\n\r\n" + Smuggled), Expect.Refuse(400, "/a")),
        ["chunk.size-empty"] = new(Post("Transfer-Encoding: chunked\r\n", "\r\nhello\r\n0\r\n\r\n" + Smuggled), Expect.Refuse(400, "/a")),
        ["chunk.size-space-inside"] = new(Post("Transfer-Encoding: chunked\r\n", "5 5\r\nhello\r\n0\r\n\r\n" + Smuggled), Expect.Refuse(400, "/a")),
        ["chunk.size-leading-space"] = new(Post("Transfer-Encoding: chunked\r\n", " 5\r\nhello\r\n0\r\n\r\n" + Smuggled), Expect.Refuse(400, "/a")),
        ["chunk.size-trailing-space"] = new(Post("Transfer-Encoding: chunked\r\n", "5 \r\nhello\r\n0\r\n\r\n" + Smuggled), Expect.Refuse(400, "/a")),
        ["chunk.size-space-before-extension"] = new(Post("Transfer-Encoding: chunked\r\n", "5 ;x\r\nhello\r\n0\r\n\r\n"), Expect.Accept("/a")),
        ["chunk.data-longer-than-size"] = new(Post("Transfer-Encoding: chunked\r\n", "5\r\nhelloXX\r\n0\r\n\r\n" + Smuggled), Expect.Refuse(400, "/a")),
        ["chunk.data-shorter-than-size"] = new(Post("Transfer-Encoding: chunked\r\n", "3\r\nhello\r\n0\r\n\r\n" + Smuggled), Expect.Refuse(400, "/a")),
        ["chunk.data-ends-in-bare-lf"] = new(Post("Transfer-Encoding: chunked\r\n", "5\r\nhello\n0\r\n\r\n" + Smuggled), Expect.Refuse(400, "/a")),
        ["chunk.size-ends-in-bare-lf"] = new(Post("Transfer-Encoding: chunked\r\n", "5\nhello\r\n0\r\n\r\n" + Smuggled), Expect.Refuse(400, "/a")),
        ["chunk.last-ends-in-bare-lfs"] = new(Post("Transfer-Encoding: chunked\r\n", "5\r\nhello\r\n0\n\n" + Smuggled), Expect.Refuse(400, "/a")),
        ["chunk.extension-past-4-kb"] = new(Post("Transfer-Encoding: chunked\r\n", "5;" + new string('a', 64 * 1024) + "\r\nhello\r\n0\r\n\r\n" + After), Expect.Refuse(400, "/a")),
        ["chunk.extension-quoted"] = new(Post("Transfer-Encoding: chunked\r\n", "5;a=\"b c\"\r\nhello\r\n0\r\n\r\n"), Expect.Accept("/a")),
        ["chunk.extension-with-no-name"] = new(Post("Transfer-Encoding: chunked\r\n", "5;\r\nhello\r\n0\r\n\r\n"), Expect.Either("/a")),
        ["chunk.extension-with-nul"] = new(Post("Transfer-Encoding: chunked\r\n", "5;a=\0\r\nhello\r\n0\r\n\r\n" + After), Expect.Refuse(400, "/a")),
        ["chunk.trailer"] = new(Post("Transfer-Encoding: chunked\r\n", "5\r\nhello\r\n0\r\nX-T: y\r\n\r\n"), Expect.Accept("/a")),
        ["chunk.trailer-with-no-colon"] = new(Post("Transfer-Encoding: chunked\r\n", "5\r\nhello\r\n0\r\nnot a field\r\n\r\n"), Expect.Either("/a")),
        ["chunk.trailer-folded"] = new(Post("Transfer-Encoding: chunked\r\n", "5\r\nhello\r\n0\r\nX-T: y\r\n z\r\n\r\n"), Expect.Either("/a")),
        ["chunk.trailer-with-nul"] = new(Post("Transfer-Encoding: chunked\r\n", "5\r\nhello\r\n0\r\nX-T: a\0b\r\n\r\n" + Smuggled), Expect.Refuse(400, "/a")),
        // The trailer line that takes the trailers past their limit ("3") also reads as a chunk size. Read right, the
        // empty line after it ends the message and "X" is a bad next request, so /smuggled is never a request; a
        // server that refused and then read on from "3" would take "\r\nX" as data and answer /smuggled.
        ["chunk.trailers-past-the-limit-hiding-a-chunk"] = new(Post("Transfer-Encoding: chunked\r\n", "5\r\nhello\r\n0\r\n" + TrailerFiller(LeanServerLimits.MaxTrailerBytes - 2) + "3\r\n\r\nX\r\n0\r\n\r\n" + Smuggled), Expect.RefuseAny("/a")),

        // Line ends (RFC 9112 2.2): a bare CR is refused or made a space; a bare LF may end a line. Either way,
        // nothing hidden behind one is answered.
        ["line.bare-lf-throughout"] = new("GET /a HTTP/1.1\nHost: x\n\n", Expect.Either("/a")),
        ["line.bare-lf-ending-the-request-line"] = new("GET /a HTTP/1.1\nHost: x\r\n\r\n", Expect.Refuse(400)),
        ["line.bare-lf-between-headers"] = new(Get("X-A: b\nX-C: d\r\n"), Expect.Either("/a")),
        ["line.bare-lf-hiding-a-length"] = new(Post($"X-A: b\nContent-Length: {Smuggled.Length}\r\n", Smuggled), Expect.RefuseAny()),
        ["line.bare-cr-between-headers"] = new(Get("X-A: b\rX-C: d\r\n"), Expect.Refuse(400)),
        ["line.bare-cr-hiding-a-length"] = new(Post($"X-A: b\rContent-Length: {Smuggled.Length}\r\n", Smuggled), Expect.Refuse(400)),
        ["line.bare-cr-in-request-line"] = new(Line("GET /a\rb HTTP/1.1"), Expect.Refuse(400)),
        ["line.empty-line-before-request"] = new("\r\n" + Line("GET /a HTTP/1.1"), Expect.Either("/a")),
        ["line.whitespace-before-first-header"] = new("GET /a HTTP/1.1\r\n Host: x\r\nHost: x\r\n\r\n", Expect.Refuse(400)),

        // Control bytes and malformed field lines (RFC 9110 5.1, 5.5; RFC 9112 5.1).
        ["field.nul-in-name"] = new(Get("X-A\0B: c\r\n"), Expect.Refuse(400)),
        ["field.nul-in-value"] = new(Get("X-A: b\0c\r\n"), Expect.Refuse(400)),
        ["field.control-in-value"] = new(Get("X-A: b\u0001c\r\n"), Expect.Refuse(400)),
        ["field.escape-in-value"] = new(Get("X-A: b\u001bc\r\n"), Expect.Refuse(400)),
        ["field.del-in-value"] = new(Get("X-A: b\u007fc\r\n"), Expect.Refuse(400)),
        ["field.del-in-name"] = new(Get("X-A\u007f: c\r\n"), Expect.Refuse(400)),
        ["field.obs-text-in-value"] = new(Get("X-A: caf\u00e9\r\n"), Expect.Either("/a")),
        ["field.space-before-colon"] = new(Get("X-A : b\r\n"), Expect.Refuse(400)),
        ["field.tab-before-colon"] = new(Get("X-A\t: b\r\n"), Expect.Refuse(400)),
        ["field.space-before-colon-on-a-length"] = new(Post($"Content-Length : {Smuggled.Length}\r\n", Smuggled), Expect.Refuse(400)),
        ["field.empty-name"] = new(Get(": b\r\n"), Expect.Refuse(400)),
        ["field.no-colon"] = new(Get("X-A b\r\n"), Expect.Refuse(400)),
        ["field.non-ascii-name"] = new(Get("X-\u00e9: b\r\n"), Expect.Refuse(400)),
        ["field.separator-in-name"] = new(Get("X{A}: b\r\n"), Expect.Refuse(400)),
        ["field.folded-length"] = new(Post($"Content-Length:\r\n {Smuggled.Length}\r\n", Smuggled), Expect.Refuse(400)),

        // Host (RFC 9112 3.2): HTTP/1.1 needs exactly one, and a valid one; absolute-form's authority wins.
        ["host.two-different"] = new("GET /a HTTP/1.1\r\nHost: a.example\r\nHost: b.example\r\n\r\n", Expect.Refuse(400)),
        ["host.two-the-same"] = new("GET /a HTTP/1.1\r\nHost: a.example\r\nHost: a.example\r\n\r\n", Expect.Refuse(400)),
        ["host.a-list"] = new("GET /a HTTP/1.1\r\nHost: a.example, b.example\r\n\r\n", Expect.Refuse(400)),
        ["host.port-not-a-number"] = new("GET /a HTTP/1.1\r\nHost: a.example:abc\r\n\r\n", Expect.Refuse(400)),
        ["host.two-ports"] = new("GET /a HTTP/1.1\r\nHost: a.example:80:81\r\n\r\n", Expect.Refuse(400)),
        ["host.unclosed-ipv6"] = new("GET /a HTTP/1.1\r\nHost: [::1\r\n\r\n", Expect.Refuse(400)),
        ["host.missing-on-http-1.0"] = new("GET /a HTTP/1.0\r\n\r\n", Expect.EitherThenClose("/a")),
        ["host.absolute-form-without-host"] = new(Line("GET http://a.example/a HTTP/1.1").Replace("Host: x\r\n", string.Empty), Expect.Refuse(400)),
        ["host.absolute-form-with-user-info"] = new("GET http://u@b.example/a HTTP/1.1\r\nHost: b.example\r\n\r\n", Expect.Refuse(400)),
        ["host.absolute-form-empty-authority"] = new("GET http:///a HTTP/1.1\r\nHost: a.example\r\n\r\n", Expect.Refuse(400)),
        ["host.absolute-form-bad-port"] =new("GET http://a.example:x/a HTTP/1.1\r\nHost: a.example\r\n\r\n", Expect.Refuse(400)),
        ["host.absolute-form-same-host"] = new("GET http://a.example/a HTTP/1.1\r\nHost: a.example\r\n\r\n", Expect.Accept("/a")),
        // RFC 9112 3.2.2: the target's authority is the host, never the Host header: refused, or answered as a.example.
        ["host.absolute-form-other-host"] = new("GET http://a.example/a HTTP/1.1\r\nHost: b.example\r\n\r\n", Expect.Either("/a") with { Host = "a.example" }),

        // Methods (RFC 9110 9.1: a token, case-sensitive).
        ["method.lowercase"] = new(Line("get /a HTTP/1.1"), Expect.Accept("/a")),
        ["method.custom-token"] = new(Line("PURGE /a HTTP/1.1"), Expect.Accept("/a")),
        ["method.control-byte"] = new(Line("GE\u0001T /a HTTP/1.1"), Expect.Refuse(400)),
        ["method.non-ascii"] = new(Line("G\u00c9T /a HTTP/1.1"), Expect.Refuse(400)),
        ["method.empty"] = new(Line(" /a HTTP/1.1"), Expect.Refuse(400)),
        ["method.separator"] = new(Line("GET:X /a HTTP/1.1"), Expect.Refuse(400)),
        ["method.two-spaces-after"] = new(Line("GET  /a HTTP/1.1"), Expect.Either("/a")),
        ["method.tabs-between"] = new(Line("GET\t/a\tHTTP/1.1"), Expect.Either("/a")),

        // Request targets (RFC 9112 3.2).
        ["target.space-inside"] = new(Line("GET /a b HTTP/1.1"), Expect.RefuseAny()),
        ["target.space-and-a-version-inside"] = new(Line("GET /a HTTP/1.1 /b HTTP/1.1"), Expect.RefuseAny()),
        ["target.tab-inside"] = new(Line("GET /a\tb HTTP/1.1"), Expect.RefuseAny()),
        ["target.nul-inside"] = new(Line("GET /a\0b HTTP/1.1"), Expect.Refuse(400)),
        ["target.control-inside"] = new(Line("GET /a\u0001b HTTP/1.1"), Expect.Refuse(400)),
        ["target.del-inside"] = new(Line("GET /a\u007fb HTTP/1.1"), Expect.Refuse(400)),
        ["target.non-ascii-inside"] = new(Line("GET /caf\u00e9 HTTP/1.1"), Expect.Refuse(400)),
        ["target.fragment"] = new(Line("GET /a#frag HTTP/1.1"), Expect.Refuse(400)),
        // A proxy that drops the fragment sees /public; resolving the dot segments across it would make it /admin.
        ["target.fragment-with-dot-segments"] = new(Line("GET /public#/../admin HTTP/1.1"), Expect.Refuse(400)),
        ["target.star-on-a-get"] = new(Line("GET * HTTP/1.1"), Expect.Refuse(400)),
        ["target.star-on-options"] = new(Line("OPTIONS * HTTP/1.1"), Expect.Accept("")),
        ["target.authority-form-on-a-get"] = new(Line("GET a.example:80 HTTP/1.1"), Expect.Refuse(400)),
        ["target.missing"] = new(Line("GET HTTP/1.1"), Expect.RefuseAny()),

        // Versions (RFC 9112 2.3, 2.6): an HTTP version this server doesn't speak is 505; no version is no request.
        ["version.1.2"] = new(Line("GET /a HTTP/1.2"), Expect.RefuseAny()),
        ["version.0.9"] = new(Line("GET /a HTTP/0.9"), Expect.RefuseAny()),
        ["version.3.0"] = new(Line("GET /a HTTP/3.0"), Expect.RefuseAny()),
        ["version.1-without-minor"] = new(Line("GET /a HTTP/1"), Expect.RefuseAny()),
        ["version.lowercase"] = new(Line("GET /a http/1.1"), Expect.RefuseAny()),
        ["version.trailing-space"] = new(Line("GET /a HTTP/1.1 "), Expect.RefuseAny()),
        ["version.missing"] = new(Line("GET /a"), Expect.RefuseAny()),
        ["version.not-http"] = new(Line("GET /a FTP/1.1"), Expect.RefuseAny()),

        // Pipelined valid requests are each answered, in order, with their bodies read by their own framing.
        ["pipeline.lengths-and-chunks"] = new(Post("Content-Length: 5\r\n", "hello") + "POST /b HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\n\r\n" + Chunked + Line("GET /c HTTP/1.1"), Expect.Accept("/a", "/b", "/c")),
        ["pipeline.body-that-looks-like-a-request"] = new(Post($"Content-Length: {Smuggled.Length}\r\n", Smuggled) + Line("GET /b HTTP/1.1"), Expect.Accept("/a", "/b")),
        ["pipeline.chunk-that-looks-like-a-request"] = new(Post("Transfer-Encoding: chunked\r\n", $"{Smuggled.Length:x}\r\n{Smuggled}\r\n0\r\n\r\n") + Line("GET /b HTTP/1.1"), Expect.Accept("/a", "/b")),
        ["pipeline.head-then-get"] = new(Line("HEAD /a HTTP/1.1") + Line("GET /b HTTP/1.1"), Expect.Accept("/a", "/b")),
        ["pipeline.many-small"] = new(string.Concat(Enumerable.Range(0, 20).Select(i => Line($"GET /p{i} HTTP/1.1"))), Expect.Accept(Enumerable.Range(0, 20).Select(i => $"/p{i}").ToArray())),
    };

    /// <summary>Limits of LeanServer the corpus is built around.</summary>
    private static class LeanServerLimits
    {
        public const int MaxTrailerBytes = 8192;
    }

    public static TheoryData<string> CorpusNames()
    {
        var names = new TheoryData<string>();
        foreach (string name in Corpus.Keys) names.Add(name);
        return names;
    }

    #endregion

    #region Generated variants

    /// <summary>
    /// More variants of the framing headers and chunk lines than the corpus spells out, for the comparison with
    /// Kestrel: each has a body a lenient reader and a strict one would split differently.
    /// </summary>
    private static readonly Dictionary<string, string> Generated = MakeGenerated();

    private static Dictionary<string, string> MakeGenerated()
    {
        var made = new Dictionary<string, string>();
        string[] lengths =
        {
            "5", "05", "+5", "-5", "5 ", " 5", "5,5", "5, 5", "5,6", "5;", "0x5", "5.0", "5e0", "\u00b9", "", "five",
            "5\v", "5\f", "18446744073709551621", "-0", "0", "\t5",
        };
        foreach (string value in lengths)
            made[$"cl={Escape(value)}"] = Post($"Content-Length: {value}\r\n", "hello" + After);
        string[] codings =
        {
            "chunked", "CHUNKED", "ChUnKeD", "chunked ", "\tchunked", "chunked,", ",chunked", ", chunked", "chunked, chunked",
            "identity", "identity, chunked", "gzip, chunked", "chunked, gzip", "chunked;q=1", "\"chunked\"", "xchunked",
            "chunkedx", "chunk", "x, chunked", "chunked\v", "ch unked", "chunked\u00a0", "\u00a0chunked",
        };
        foreach (string value in codings)
            made[$"te={Escape(value)}"] = Post($"Transfer-Encoding: {value}\r\n", Chunked + After);
        string[] names = { "Transfer-Encoding", "transfer-encoding", "Transfer-encoding", "Transfer_Encoding", "Transfer-Encoding ", " Transfer-Encoding", "XTransfer-Encoding", "Transfer-Encoding\t" };
        foreach (string name in names)
            made[$"te-name={Escape(name)}"] = Post($"{name}: chunked\r\n", Chunked + After);
        string[] sizes =
        {
            "5", "05", "0000000000000005", "00000000000000005", "5 ", "5\t", " 5", "5;x", "5 ;x", "5;x=y", "5;x=\"y\"", "5;",
            "+5", "-5", "0x5", "5x", "g", "5\v", "5\0", "5;\u00e9", "5 5", "5,",
        };
        foreach (string size in sizes)
            made[$"chunk-size={Escape(size)}"] = Post("Transfer-Encoding: chunked\r\n", size + "\r\nhello\r\n0\r\n\r\n" + After);
        string[] versions = { "HTTP/1.1", "HTTP/1.0", "HTTP/1.2", "HTTP/2", "HTTP/2.0", "HTTP/1.01", "HTTP/01.1", "HTTP/1.1\t", "HTTP/ 1.1", "HTTPS/1.1", "HTTP/1.1x" };
        foreach (string version in versions)
            made[$"version={Escape(version)}"] = $"GET /a {version}\r\nHost: x\r\n\r\n";
        string[] hosts = { "a.example", "a.example:80", "a.example:", "[::1]", "[::1]:80", "a.example:65536", "a.example:-1", "a b", "a.example\t", "a.example:80x", "1.2.3.4", "a_b.example", "a.example:080" };
        foreach (string host in hosts)
            made[$"host={Escape(host)}"] = $"GET /a HTTP/1.1\r\nHost: {host}\r\n\r\n";
        return made;
    }

    private static string Escape(string text)
    {
        var escaped = new StringBuilder();
        foreach (char c in text)
            escaped.Append(c is < ' ' or >= '\u007f' or ' ' ? $"\\x{(int)c:x2}" : c.ToString());
        return escaped.ToString();
    }

    public static TheoryData<string> AllNames()
    {
        var names = new TheoryData<string>();
        foreach (string name in Corpus.Keys) names.Add(name);
        foreach (string name in Generated.Keys) names.Add(name);
        return names;
    }

    private static string Raw(string name) => Corpus.TryGetValue(name, out Case found) ? found.Raw : Generated[name];

    #endregion

    #region What Kestrel decides differently

    /// <summary>
    /// Cases where Kestrel and LeanServer legitimately differ: the RFCs let a server either refuse or accept these, and
    /// both answers are safe (each case checks that nothing is read out of step). Kept short; each entry says why.
    /// </summary>
    private static readonly Dictionary<string, string> AllowedDifferences = new()
    {
        ["clte.cl-then-te-hiding-a-request"] = TeWithLength,
        ["clte.te-then-cl-hiding-a-request"] = TeWithLength,
        ["clte.cl-hides-a-request-te-reads"] = TeWithLength,
        ["clte.te-in-caps-with-cl"] = TeWithLength,
        ["clte.both-on-http-1.0"] = TeWithLength,
        ["cl.same-length-twice"] = "RFC 9110 8.6 lets a recipient take the same length given twice (LeanServer) or refuse it (Kestrel).",
        ["field.control-in-value"] = KestrelTakesControls,
        ["field.escape-in-value"] = KestrelTakesControls,
        ["field.del-in-value"] = KestrelTakesControls,
        ["field.del-in-name"] = KestrelTakesControls,
        ["field.separator-in-name"] = KestrelTakesControls,
        ["target.control-inside"] = KestrelTakesControls,
        ["target.del-inside"] = KestrelTakesControls,
        ["target.tab-inside"] = KestrelTakesControls,
        ["line.bare-cr-in-request-line"] = KestrelTakesControls,
        ["chunk.extension-with-nul"] = KestrelTakesControls,
        ["field.obs-text-in-value"] = "RFC 9110 5.5 allows obs-text (bytes past 0x7F) in a value (LeanServer); Kestrel refuses them.",
        ["line.bare-lf-throughout"] = BareLf,
        ["line.bare-lf-ending-the-request-line"] = BareLf,
        ["line.bare-lf-between-headers"] = BareLf,
        ["line.bare-lf-hiding-a-length"] = BareLf,
        ["line.empty-line-before-request"] = "RFC 9112 2.2: a server SHOULD skip an empty line before the request line (Kestrel); LeanServer refuses it, which reads nothing out of step.",
        ["chunk.size-space-before-extension"] = "RFC 9112 7.1 allows whitespace (BWS) before a chunk extension's semicolon (LeanServer); Kestrel refuses it.",
        ["chunk-size=5\\x20;x"] = "RFC 9112 7.1 allows whitespace (BWS) before a chunk extension's semicolon (LeanServer); Kestrel refuses it.",
        ["chunk.trailer-folded"] = Trailers,
        ["chunk.trailer-with-no-colon"] = Trailers,
        ["chunk.extension-past-4-kb"] = "LeanServer limits a chunk line to 4 KB and refuses past it; Kestrel has no such limit. A limit, not a different reading.",
        ["host=a.example:"] = "RFC 3986 3.2.3: a port may be empty (port = *DIGIT), so LeanServer takes it; Kestrel refuses it.",
        ["host.absolute-form-other-host"] = "RFC 9112 3.2.2: the target's host stands for the Host header (LeanServer answers it as a.example); Kestrel refuses the mismatch.",
        ["host.absolute-form-with-user-info"] = "RFC 9110 4.2.4: userinfo in an http URI should be treated as an error (LeanServer refuses); Kestrel drops it.",
        // Kestrel keeps this connection open and answers the request after the chunks: see KestrelAnswersHidden.
        ["te.on-http-1.0-kept-alive"] = "RFC 9112 6.1: Transfer-Encoding on HTTP/1.0 must close the connection after the request. LeanServer does; Kestrel reads on.",
    };

    private const string TeWithLength =
        "RFC 9112 6.3: with both Content-Length and Transfer-Encoding a server may refuse (LeanServer) or read the chunks and close after (Kestrel); neither reads on.";

    private const string KestrelTakesControls =
        "A control byte, DEL or separator where RFC 9110 5.1, 5.5 and RFC 9112 3.2, 7.1 allow none: LeanServer refuses it; Kestrel lets it through.";

    private const string BareLf = "RFC 9112 2.2 lets a recipient take a bare LF as a line end (Kestrel) or not (LeanServer refuses the request).";

    private const string Trailers =
        "LeanServer drops trailer lines without reading them as fields; Kestrel reads and refuses these. Both end the body at the same empty line.";

    /// <summary>Cases where Kestrel itself answers the hidden request, so only LeanServer is held to never doing so.</summary>
    private static readonly HashSet<string> KestrelAnswersHidden = new() { "te.on-http-1.0-kept-alive" };

    /// <summary>
    /// Cases Kestrel answers differently from one .NET version to the next, so only LeanServer is held to anything:
    /// Kestrel on .NET 10 takes a signed Content-Length (+5, -0) and, for +5, answers the request hidden after the
    /// body; on .NET 11 it refuses them, as LeanServer does (RFC 9110 8.6: the length is 1*DIGIT).
    /// </summary>
    private static readonly HashSet<string> KestrelVaries = new() { "cl.plus-sign", "cl=+5", "cl=-0" };

    #endregion

    [Theory]
    [MemberData(nameof(CorpusNames))]
    public async Task LeanServer_answers_each_request_as_the_rfcs_say(string name)
    {
        Case test = Corpus[name];
        Outcome outcome = await servers.Send(servers.LeanPort, test.Raw + Next);
        test.Expect.Check(outcome);
    }

    [Theory]
    [MemberData(nameof(AllNames))]
    public async Task LeanServer_and_Kestrel_make_the_same_decision(string name)
    {
        string raw = Raw(name) + Next;
        Outcome lean = await servers.Send(servers.LeanPort, raw);
        Outcome kestrel = await servers.Send(servers.KestrelPort, raw);
        // Neither may ever answer a hidden request.
        Assert.False(lean.Paths.Contains("/smuggled"), "LeanServer answered a hidden request: " + lean);
        if (KestrelVaries.Contains(name)) return;
        if (!KestrelAnswersHidden.Contains(name))
            Assert.False(kestrel.Paths.Contains("/smuggled"), "Kestrel answered a hidden request: " + kestrel);
        if (AllowedDifferences.ContainsKey(name))
        {
            // Kept short: an entry whose difference has gone is taken off the list.
            Assert.True(lean.Decision != kestrel.Decision, $"no longer differs, so take it off the list: {lean.Decision} ({lean})");
            return;
        }
        Assert.True(lean.Decision == kestrel.Decision,
            $"LeanServer {lean.Decision} ({lean}), Kestrel {kestrel.Decision} ({kestrel})");
    }

    [Fact]
    public void Every_allowed_difference_is_a_case_that_exists()
    {
        foreach (string name in AllowedDifferences.Keys.Concat(KestrelVaries))
            Assert.True(Corpus.ContainsKey(name) || Generated.ContainsKey(name), name);
    }

    #region Expectations

    public sealed record Case(string Raw, Expect Expect);

    private enum Kind
    {
        // Every request answered 2xx, in order, then /next, and the connection closed as /next asked.
        Accept,
        // Refused with Status (any 4xx or 5xx, or no answer, when null) after Reached were answered, then closed.
        Refuse,
        // Either of the two, as the RFCs allow.
        Either,
        // Either of the two for the first request, but the connection closes after it: /next is never answered.
        EitherThenClose,
    }

    public sealed record Expect
    {
        private Kind kind;
        private int? status;
        private string[] paths = Array.Empty<string>();

        /// <summary>When accepted, the Host the handler must see (absolute-form's authority).</summary>
        public string Host { get; init; }

        public static Expect Accept(params string[] paths) => new() { kind = Kind.Accept, paths = paths };

        public static Expect Refuse(int status, params string[] reached) => new() { kind = Kind.Refuse, status = status, paths = reached };

        public static Expect RefuseAny(params string[] reached) => new() { kind = Kind.Refuse, paths = reached };

        public static Expect Either(params string[] paths) => new() { kind = Kind.Either, paths = paths };

        public static Expect EitherThenClose(params string[] paths) => new() { kind = Kind.EitherThenClose, paths = paths };

        public void Check(Outcome outcome)
        {
            string seen = outcome.ToString();
            // Always: nothing hidden is answered, and a refusal is the last answer on its connection, which closes.
            Assert.False(outcome.Paths.Contains("/smuggled"), "a hidden request was answered: " + seen);
            int refusal = outcome.Statuses.FindIndex(s => s >= 400);
            if (refusal >= 0)
            {
                Assert.True(refusal == outcome.Statuses.Count - 1, "answers after a refusal: " + seen);
                Assert.True(outcome.ClosedByServer, "a refusal left the connection open: " + seen);
            }
            Assert.True(outcome.Ended, "the connection never ended: " + seen);

            bool accepted = refusal < 0 && outcome.Statuses.Count > 0 && outcome.Paths.Count == outcome.Statuses.Count;
            switch (kind)
            {
                case Kind.Accept:
                    CheckAccepted(outcome, seen, next: true);
                    break;
                case Kind.Refuse:
                    CheckRefused(outcome, seen);
                    break;
                case Kind.Either:
                    if (accepted) CheckAccepted(outcome, seen, next: true);
                    else CheckRefused(outcome, seen);
                    break;
                case Kind.EitherThenClose:
                    Assert.False(outcome.Paths.Contains("/next"), "the connection stayed open: " + seen);
                    if (accepted) CheckAccepted(outcome, seen, next: false);
                    else CheckRefused(outcome, seen);
                    break;
            }
        }

        private void CheckAccepted(Outcome outcome, string seen, bool next)
        {
            string[] want = next ? paths.Append("/next").ToArray() : paths;
            Assert.True(want.SequenceEqual(outcome.Paths), $"expected {string.Join(" ", want)} answered: " + seen);
            Assert.True(outcome.Statuses.Count == want.Length && outcome.Statuses.All(s => s is >= 200 and < 300), "expected all 2xx: " + seen);
            Assert.True(outcome.ClosedByServer, "expected the connection closed after the last request: " + seen);
            if (Host != null) Assert.True(outcome.Hosts[0] == Host, $"expected Host {Host}: " + seen);
        }

        private void CheckRefused(Outcome outcome, string seen)
        {
            Assert.False(outcome.Paths.Contains("/next"), "read on after refusing: " + seen);
            Assert.True(paths.Take(outcome.Paths.Count).SequenceEqual(outcome.Paths) && (kind != Kind.Refuse || outcome.Paths.Count == paths.Length),
                $"expected {string.Join(" ", paths)} reached: " + seen);
            int last = outcome.Statuses.Count == 0 ? 0 : outcome.Statuses[^1];
            if (status is int exact)
            {
                Assert.True(last == exact, $"expected {exact}: " + seen);
                Assert.True(outcome.ClosedByServer, "expected the server to close: " + seen);
            }
            else Assert.True(last >= 400 || last == 0 && outcome.Statuses.Count == outcome.Paths.Count, "expected a refusal or no answer: " + seen);
        }
    }

    #endregion

    #region Sending raw bytes

    /// <summary>What came back for one connection: each answer's status, what the handler saw, and how it ended.</summary>
    public sealed record Outcome(List<int> Statuses, List<string> Paths, List<string> Hosts, bool ClosedByServer, bool Ended)
    {
        /// <summary>Accepted (the first answer 2xx) or refused (4xx, 5xx or none), and how many requests were answered.</summary>
        public string Decision => (Statuses.Count > 0 && Statuses[0] < 400 ? "accepted" : "refused") + $" with {Paths.Count} handled";

        public override string ToString() =>
            $"statuses [{string.Join(",", Statuses)}], handled [{string.Join(" ", Paths)}], {(ClosedByServer ? "closed by the server" : Ended ? "closed once the client finished sending" : "still open")}";
    }

    private sealed record Seen(string Path, string Host);

    /// <summary>LeanServer and Kestrel, each on its own loopback port, with the same handler: it reads the whole body and answers "ok".</summary>
    public sealed class Servers : IAsyncLifetime
    {
        // What each handler saw, by the client's port (each case is one connection of its own).
        private readonly ConcurrentDictionary<int, ConcurrentQueue<Seen>> seen = new();
        private WebApplication lean, kestrel;

        public int LeanPort { get; private set; }

        public int KestrelPort { get; private set; }

        private RequestDelegate Handler => async http =>
        {
            seen.GetOrAdd(http.Connection.RemotePort, _ => new ConcurrentQueue<Seen>())
                .Enqueue(new Seen(http.Request.PathBase.Value + http.Request.Path.Value, http.Request.Headers.Host.ToString()));
            var buffer = new byte[4096];
            while (await http.Request.Body.ReadAsync(buffer) > 0) { }
            http.Response.ContentLength = 2;
            await http.Response.WriteAsync("ok");
        };

        public async Task InitializeAsync()
        {
            LeanPort = TestServer.FreePort();
            WebApplicationBuilder leanBuilder = WebApplication.CreateSlimBuilder();
            leanBuilder.Logging.ClearProviders();
            leanBuilder.Services.AddSingleton<IServer>(new LeanServer("127.0.0.1", LeanPort));
            lean = leanBuilder.Build();
            lean.Run(Handler);
            await lean.StartAsync();

            WebApplicationBuilder kestrelBuilder = WebApplication.CreateSlimBuilder();
            kestrelBuilder.Logging.ClearProviders();
            kestrelBuilder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
            kestrel = kestrelBuilder.Build();
            kestrel.Run(Handler);
            await kestrel.StartAsync();
            KestrelPort = new Uri(kestrel.Urls.First()).Port;
        }

        public async Task DisposeAsync()
        {
            foreach (WebApplication app in new[] { lean, kestrel })
            {
                if (app == null) continue;
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }

        /// <summary>
        /// Sends <paramref name="raw"/> (Latin-1, so each char is one byte) on a new connection and reads until the
        /// server closes it or has been quiet for a second; then the client closes its sending side and reads what is
        /// left. Nothing here waits for long, so no case can hang.
        /// </summary>
        public async Task<Outcome> Send(int port, string raw)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromSeconds(5));
            int local = ((IPEndPoint)client.Client.LocalEndPoint).Port;
            NetworkStream stream = client.GetStream();
            var received = new MemoryStream();
            long lastData = Environment.TickCount64;
            Task reading = Task.Run(async () =>
            {
                var buffer = new byte[16 * 1024];
                try
                {
                    int read;
                    while ((read = await stream.ReadAsync(buffer)) > 0)
                    {
                        lock (received) received.Write(buffer, 0, read);
                        Volatile.Write(ref lastData, Environment.TickCount64);
                    }
                }
                catch (IOException)
                {
                    // Reset by the server: ended all the same.
                }
                catch (ObjectDisposedException)
                {
                }
            });
            try
            {
                await stream.WriteAsync(Encoding.Latin1.GetBytes(raw)).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (IOException)
            {
                // The server closed before taking it all (after refusing it): what it answered is still read.
            }
            Volatile.Write(ref lastData, Environment.TickCount64);
            long until = Environment.TickCount64 + 10_000;
            while (!reading.IsCompleted && Environment.TickCount64 - Volatile.Read(ref lastData) < 1000 && Environment.TickCount64 < until)
                await Task.Delay(20);
            bool closedByServer = reading.IsCompleted;
            if (!closedByServer)
            {
                try { client.Client.Shutdown(SocketShutdown.Send); } catch (SocketException) { }
                await Task.WhenAny(reading, Task.Delay(5000));
            }
            bool ended = reading.IsCompleted;
            // Let the handler's record of the last request land before it is read.
            await Task.Delay(20);
            byte[] bytes;
            lock (received) bytes = received.ToArray();
            List<Seen> handled = seen.TryRemove(local, out ConcurrentQueue<Seen> queue) ? queue.ToList() : new List<Seen>();
            return new Outcome(Statuses(bytes), handled.Select(s => s.Path).ToList(), handled.Select(s => s.Host).ToList(), closedByServer, ended);
        }

        /// <summary>The status of each whole response in <paramref name="bytes"/> (100 Continue left out).</summary>
        private static List<int> Statuses(byte[] bytes)
        {
            var statuses = new List<int>();
            string text = Encoding.Latin1.GetString(bytes);
            int at = 0;
            while (at < text.Length)
            {
                int headEnd = text.IndexOf("\r\n\r\n", at, StringComparison.Ordinal);
                if (headEnd < 0 || !text.AsSpan(at).StartsWith("HTTP/1.")) break;
                string[] lines = text[at..headEnd].Split("\r\n");
                int status = int.Parse(lines[0].Split(' ')[1]);
                at = headEnd + 4;
                if (status == 100) continue;
                statuses.Add(status);
                string length = lines.Skip(1).FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                bool chunked = lines.Skip(1).Any(l => l.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) && l.Contains("chunked", StringComparison.OrdinalIgnoreCase));
                if (length != null)
                {
                    // A HEAD's answer gives the length with no body: the next answer starts straight after its head.
                    int skip = int.Parse(length[15..].Trim());
                    bool headAnswer = text.AsSpan(at).StartsWith("HTTP/1.") && !text.AsSpan(Math.Min(text.Length, at + skip)).StartsWith("HTTP/1.");
                    if (!headAnswer) at += skip;
                }
                else if (chunked)
                {
                    while (true)
                    {
                        int lineEnd = text.IndexOf("\r\n", at, StringComparison.Ordinal);
                        if (lineEnd < 0) return statuses;
                        int size = Convert.ToInt32(text[at..lineEnd].Split(';')[0].Trim(), 16);
                        at = lineEnd + 2 + size + 2;
                        if (size == 0) break;
                    }
                }
            }
            return statuses;
        }
    }

    #endregion
}
