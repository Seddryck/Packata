using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Reading;

namespace Packata.Application.Testing;

public sealed class HttpApiPreviewTests
{
    private static DataEndpointReadRequest Request(string format = "ndjson") =>
        new(new("api", null, EndpointKind.Api, null, new PathLocation(["https://example.test/data"]), new(format)),
            new([new("id", "integer"), new("name", "string")]));

    [Test]
    public async Task SampleStopsAtLimitAndAuthenticates()
    {
        using var client = new HttpClient(new Handler(message =>
        {
            Assert.That(message.Headers.Accept.Single().MediaType, Is.EqualTo("application/x-ndjson"));
            Assert.That(message.Headers.Authorization?.Parameter, Is.EqualTo("test-token"));
            return Response("{\"id\":1,\"name\":\"Alice\"}\n{\"id\":2,\"name\":\"Bob\"}\n");
        }));
        var preview = new HttpApiPreview(client, message => message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "test-token"));
        var result = await preview.ReadAsync(Request(), new(1));
        Assert.Multiple(() =>
        {
            Assert.That(result.Rows.Single(), Is.EqualTo(new object?[] { 1L, "Alice" }));
            Assert.That(result.IsPartial, Is.True);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task FullReadVerifiesPackataCompletion(bool validDigest)
    {
        const string body = "{\"id\":1,\"name\":\"Alice\"}\n";
        var id = Guid.NewGuid().ToString("N");
        using var client = new HttpClient(new Handler(message =>
        {
            if (message.RequestUri!.AbsolutePath == "/data")
            {
                var response = Response(body);
                response.Headers.Add("Packata-Transfer-Id", id);
                response.Headers.Add("Packata-Completion", $"/transfers/{id}");
                return response;
            }
            return Response(JsonSerializer.Serialize(new
            {
                id, state = "complete", bytes = Encoding.UTF8.GetByteCount(body),
                sha256 = validDigest ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))) : "wrong"
            }), "application/json");
        }));
        var preview = new HttpApiPreview(client);
        if (validDigest)
            Assert.That((await preview.ReadAsync(Request(), new(2))).IsPartial, Is.False);
        else
            _ = Assert.ThrowsAsync<HttpApiPreviewException>(() => preview.ReadAsync(Request(), new(2)));
    }

    [Test]
    public async Task PackataNdjsonPreservesExactNumbersAndTimestampKinds()
    {
        const string body = """
            {"id":"9007199254740993","amount":"1234567890123456.123456","naive":"2025-01-01T14:30:45.0000000","zoned":"2025-01-01T14:30:45.0000000Z"}
            """;
        var schema = new DataSchema([
            new("id", "integer"),
            new("amount", "number", Constraints: [new("precision", 22), new("scale", 6)]),
            new("naive", "timestamp", Constraints: [new("timezone", false)]),
            new("zoned", "timestamp", Constraints: [new("timezone", true)])
        ]);
        using var client = new HttpClient(new Handler(_ => Response(body + "\n")));
        var sample = await new HttpApiPreview(client).ReadAsync(Request() with { Schema = schema }, new(5));
        Assert.That(sample.Rows.Single(), Is.EqualTo(new object?[]
        {
            9007199254740993L, 1234567890123456.123456m, new DateTime(2025, 1, 1, 14, 30, 45),
            new DateTimeOffset(2025, 1, 1, 14, 30, 45, TimeSpan.Zero)
        }));
        Assert.That(((DateTime)sample.Rows[0][2]!).Kind, Is.EqualTo(DateTimeKind.Unspecified));
    }

    [Test]
    public async Task EmptyResponsePreservesDeclaredColumns()
    {
        using var client = new HttpClient(new Handler(_ => Response("")));
        var result = await new HttpApiPreview(client).ReadAsync(Request(), new());
        Assert.Multiple(() =>
        {
            Assert.That(result.Columns.Select(column => column.Name), Is.EqualTo(new[] { "id", "name" }));
            Assert.That(result.Rows, Is.Empty);
            Assert.That(result.IsPartial, Is.False);
        });
    }

    [Test]
    public void UnsupportedFormatDoesNotOpenEndpoint()
    {
        using var client = new HttpClient(new Handler(_ => throw new AssertionException("Unexpected HTTP request.")));
        Assert.ThrowsAsync<HttpApiPreviewException>(() => new HttpApiPreview(client).ReadAsync(Request("avro"), new()));
    }

    [Test]
    public void ByteLimitRejectsOversizedResponse()
    {
        using var client = new HttpClient(new Handler(_ => Response("{\"id\":1,\"name\":\"Alice\"}\n")));
        Assert.ThrowsAsync<HttpApiPreviewException>(() => new HttpApiPreview(client, maximumBytes: 4).ReadAsync(Request(), new()));
    }

    [Test]
    public void CancelledPreviewDoesNotOpenEndpoint()
    {
        using var client = new HttpClient(new Handler(_ => throw new AssertionException("Unexpected HTTP request.")));
        Assert.ThrowsAsync<OperationCanceledException>(() => new HttpApiPreview(client).ReadAsync(Request(), new(), new CancellationToken(true)));
    }

    [TestCase("{\"id\":\"invalid\",\"name\":\"Alice\"}\n")]
    [TestCase("{\"name\":\"Alice\"}\n")]
    [TestCase("not-json\n")]
    public void RejectsMalformedOrMismatchedRows(string body)
    {
        using var client = new HttpClient(new Handler(_ => Response(body)));
        Assert.ThrowsAsync<HttpApiPreviewException>(() => new HttpApiPreview(client).ReadAsync(Request(), new()));
    }

    [TestCase("application/json")]
    [TestCase("text/plain")]
    public void RejectsWrongMediaType(string media)
    {
        using var client = new HttpClient(new Handler(_ => Response("{}", media)));
        Assert.ThrowsAsync<HttpApiPreviewException>(() => new HttpApiPreview(client).ReadAsync(Request(), new()));
    }

    [Test]
    public void RejectsRedirect()
    {
        using var client = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.Redirect)));
        Assert.ThrowsAsync<HttpApiPreviewException>(() => new HttpApiPreview(client).ReadAsync(Request(), new()));
    }

    private static HttpResponseMessage Response(string body, string media = "application/x-ndjson") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, media) };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
