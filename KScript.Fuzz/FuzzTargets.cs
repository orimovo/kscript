using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;

using KScript.Pages;
using KScript.Runtime;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace KScript.Fuzz
{
    /// <summary>
    /// The fuzz targets: libFuzzer calls them through Program, and KScript.Tests' FuzzSmokeTests compiles this file in
    /// and calls them with the seed corpus and its mutations. A target returns for any input a reader may refuse, and
    /// throws (or hangs, or crashes) only for a fault in the reader.
    /// </summary>
    internal static class FuzzTargets
    {
        /// <summary>The shortest text PlainJsonReader reads; anything shorter goes to the ordinary reader.</summary>
        internal const int PlainMinimum = 4096;

        /// <summary>The length from which PlainJsonReader splits a top-level array of rows across threads.</summary>
        internal const int RowsMinimum = 1024 * 1024;

        /// <summary>
        /// JSON reading: the input as it is, then shaped so the fast path reads it (padded with trailing spaces to its
        /// minimum, and as the first item of a long array), and now and then repeated into a document large enough to
        /// be read as rows in parallel.
        /// </summary>
        public static void Json(ReadOnlySpan<byte> data)
        {
            string text = Encoding.UTF8.GetString(data);
            ParseJson(text);
            if (text.Length < PlainMinimum) ParseJson(text + new string(' ', PlainMinimum - text.Length));
            ParseJson("[" + text + ",\"" + new string('x', PlainMinimum) + "\"]");
            // A megabyte per input would slow the fuzzer tenfold, so only one input length in 32 gets the parallel reader.
            if (text.Length is > 0 and <= 256 && text.Length % 32 == 1) ParseJson(Rows(text));
        }

        private static string Rows(string item)
        {
            var rows = new StringBuilder(RowsMinimum + item.Length + 2).Append('[');
            while (rows.Length < RowsMinimum) rows.Append(item).Append(',');
            rows[^1] = ']';
            return rows.ToString();
        }

        private static void ParseJson(string text)
        {
            try
            {
                Values.ParseJson(text);
            }
            catch (KScriptException ex) when (ex.Type == ErrorTypes.Json)
            {
                // The reader's own answer to text that isn't JSON.
            }
        }

        /// <summary>
        /// HTTP request reading: the input as the bytes one client sends on one connection, answered by LeanServer
        /// with an application that reads every request's body to its end. Twice: as one read, and in reads of 7
        /// bytes, so heads, chunk sizes and CRLFs arrive split.
        /// </summary>
        public static void Http(ReadOnlySpan<byte> data)
        {
            byte[] request = data.ToArray();
            LeanServer.AnswerInMemoryAsync(EchoApplication, request).GetAwaiter().GetResult();
            LeanServer.AnswerInMemoryAsync(EchoApplication, request, readSize: 7).GetAwaiter().GetResult();
        }

        /// <summary>The application the HTTP target answers with (see <see cref="Application"/>).</summary>
        internal static readonly Microsoft.AspNetCore.Hosting.Server.IHttpApplication<IFeatureCollection> EchoApplication = new Application();

        /// <summary>
        /// Reads all of each request (target, headers, body) and answers with its size. A request the server can't read
        /// fails with <see cref="BadHttpRequestException"/>, which is answered with its status; any other failure is a
        /// fault, so it is thrown on, out of the connection.
        /// </summary>
        private sealed class Application : IHttpApplication<IFeatureCollection>
        {
            public IFeatureCollection CreateContext(IFeatureCollection contextFeatures) => contextFeatures;

            public async Task ProcessRequestAsync(IFeatureCollection features)
            {
                IHttpRequestFeature request = features.Get<IHttpRequestFeature>();
                long size = request.Method.Length + request.Scheme.Length + request.PathBase.Length + request.Path.Length
                            + request.QueryString.Length + request.RawTarget.Length + request.Protocol.Length;
                foreach (KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues> header in request.Headers)
                    size += header.Key.Length + header.Value.ToString().Length;
                byte[] buffer = new byte[4096];
                int read;
                while ((read = await request.Body.ReadAsync(buffer)) > 0) size += read;

                IHttpResponseFeature response = features.Get<IHttpResponseFeature>();
                byte[] answer = Encoding.ASCII.GetBytes(size.ToString(System.Globalization.CultureInfo.InvariantCulture));
                response.StatusCode = 200;
                response.Headers.ContentLength = answer.Length;
                await features.Get<IHttpResponseBodyFeature>().Stream.WriteAsync(answer);
            }

            public void DisposeContext(IFeatureCollection context, Exception exception)
            {
                if (exception != null && exception is not BadHttpRequestException)
                    throw new InvalidOperationException("The server failed reading a request.", exception);
            }
        }
    }
}
