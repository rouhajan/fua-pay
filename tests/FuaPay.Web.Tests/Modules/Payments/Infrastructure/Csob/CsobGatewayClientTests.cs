using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using FuaPay.Web.Modules.Payments.Infrastructure.Csob;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FuaPay.Web.Tests.Modules.Payments.Infrastructure.Csob;

public sealed class CsobGatewayClientTests
{
    private static readonly DateTimeOffset CurrentTime =
        new(2026, 7, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task EchoAsync_VerifiesSignedResponse()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = "OK",
                signature = "gateway-signature"
            });
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(handler, signature);

        var result = await client.EchoAsync();

        Assert.Equal(0, result.ResultCode);
        Assert.Equal("OK", result.ResultMessage);
        Assert.Equal(
            "M1MIPS0000|20260701120000",
            Assert.Single(signature.SignedTexts));
        Assert.Equal(
            "20260701120001|0|OK",
            Assert.Single(signature.VerifiedTexts));
    }

    [Fact]
    public async Task EchoAsync_VerifiesExactUnmodifiedResponseValues()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = " OK ",
                signature = "gateway-signature"
            });
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(handler, signature);

        var result = await client.EchoAsync();

        Assert.Equal(" OK ", result.ResultMessage);
        Assert.Equal(
            "20260701120001|0| OK ",
            Assert.Single(signature.VerifiedTexts));
    }

    [Fact]
    public async Task EchoPostAsync_UsesOfficialJsonContractAndVerifiesResponse()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = "OK",
                signature = "gateway-signature"
            });
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(handler, signature);

        var result = await client.EchoPostAsync();

        Assert.Equal(0, result.ResultCode);
        Assert.Equal("OK", result.ResultMessage);
        Assert.Equal(HttpMethod.Post, handler.Request!.Method);
        Assert.Equal(
            "/api/v1.9/echo",
            handler.Request.RequestUri!.AbsolutePath);
        Assert.Equal(
            "application/json",
            handler.Request.Content!.Headers.ContentType!.MediaType);
        using var request = JsonDocument.Parse(handler.RequestBody);
        var root = request.RootElement;
        Assert.Equal(3, root.EnumerateObject().Count());
        Assert.Equal("M1MIPS0000", root.GetProperty("merchantId").GetString());
        Assert.Equal("20260701120000", root.GetProperty("dttm").GetString());
        Assert.Equal(
            "merchant-signature",
            root.GetProperty("signature").GetString());
        Assert.Equal(
            "M1MIPS0000|20260701120000",
            Assert.Single(signature.SignedTexts));
        Assert.Equal(
            "20260701120001|0|OK",
            Assert.Single(signature.VerifiedTexts));
    }

    [Fact]
    public async Task EchoPostAsync_RejectsInvalidGatewaySignature()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = "OK",
                signature = "invalid-signature"
            });
        var signature = new RecordingSignature
        {
            VerificationResult = false
        };
        var client = CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            }),
            signature);

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.EchoPostAsync());

        Assert.Contains(
            "podpis",
            exception.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            "20260701120001|0|OK",
            Assert.Single(signature.VerifiedTexts));
    }

    [Fact]
    public async Task EchoPostAsync_RejectsStaleSignedResponse()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                dttm = "20260701114959",
                resultCode = 0,
                resultMessage = "OK",
                signature = "gateway-signature"
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            }),
            signature);

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.EchoPostAsync());

        Assert.Contains(
            "časové okno",
            exception.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Single(signature.VerifiedTexts);
    }

    [Fact]
    public async Task EchoPostAsync_NonSuccessResponseIsNeverTreatedAsSigned()
    {
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent(
                    "{\"resultCode\":180,\"resultMessage\":\"Not allowed\"}",
                    Encoding.UTF8,
                    "application/json")
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(handler, signature);

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.EchoPostAsync());

        Assert.Equal(HttpStatusCode.Forbidden, exception.HttpStatusCode);
        Assert.Empty(signature.VerifiedTexts);
    }

    [Fact]
    public async Task EchoPostAsync_TimeoutAndCallerCancellationKeepExistingSemantics()
    {
        var timeoutClient = CreateClient(
            new ThrowingHandler(new TaskCanceledException()),
            new RecordingSignature());

        var timeout = await Assert.ThrowsAsync<CsobGatewayException>(
            () => timeoutClient.EchoPostAsync());

        Assert.IsType<TaskCanceledException>(timeout.InnerException);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancelledClient = CreateClient(
            new ThrowingHandler(new TaskCanceledException()),
            new RecordingSignature());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cancelledClient.EchoPostAsync(cancellation.Token));
    }

    [Fact]
    public async Task InitializeAsync_SignsRequestAndReturnsBrowserProcessUri()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "ff41e84b7e33@HA",
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = "OK",
                paymentStatus = 1,
                signature = "gateway-signature"
            });
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(handler, signature);
        var merchantData = Convert.ToBase64String([1, 2, 3]);

        var result = await client.InitializeAsync(
            new CsobPaymentInit(
                " 5547 ",
                123400,
                [new CsobPaymentCartItem("  Kredit  ", 1, 123400, "   ")],
                $" {merchantData} "));

        Assert.Equal("ff41e84b7e33@HA", result.PayId);
        Assert.Equal(1, result.PaymentStatus);
        Assert.Equal(0, result.ResultCode);
        Assert.Equal("OK", result.ResultMessage);
        Assert.StartsWith(
            "https://iapi.iplatebnibrana.csob.cz/api/v1.9/payment/process/",
            result.ProcessUri.AbsoluteUri,
            StringComparison.Ordinal);
        Assert.Equal(
            "/api/v1.9/payment/init",
            handler.Request!.RequestUri!.AbsolutePath);
        Assert.Contains(
            "\"orderNo\":\"5547\"",
            handler.RequestBody,
            StringComparison.Ordinal);
        Assert.Contains(
            $"\"merchantData\":\"{merchantData}\"",
            handler.RequestBody,
            StringComparison.Ordinal);
        Assert.Contains(
            "\"name\":\"Kredit\"",
            handler.RequestBody,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "description",
            handler.RequestBody,
            StringComparison.Ordinal);
        Assert.Contains(
            "M1MIPS0000|5547|20260701120000|payment|card|123400|CZK|true|",
            signature.SignedTexts[0],
            StringComparison.Ordinal);
        Assert.Equal(
            "ff41e84b7e33@HA|20260701120001|0|OK|1",
            Assert.Single(signature.VerifiedTexts));
    }

    [Fact]
    public async Task GetStatusAsync_ReturnsSignedAuthoritativeExpiry()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "ff41e84b7e33@HA",
                dttm = "20260701120001",
                resultCode = 130,
                resultMessage = "Payment expired",
                paymentStatus = 6,
                signature = "gateway-signature"
            });
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(handler, signature);

        var result = await client.GetStatusAsync("ff41e84b7e33@HA");

        Assert.Equal("ff41e84b7e33@HA", result.PayId);
        Assert.Equal(130, result.ResultCode);
        Assert.Equal(6, result.PaymentStatus);
        Assert.Equal(
            "ff41e84b7e33@HA|20260701120001|130|Payment expired|6",
            Assert.Single(signature.VerifiedTexts));
    }

    [Fact]
    public async Task ReverseAsync_UsesOfficialPutContractAndVerifiesResponse()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "ff41e84b7e33@HA",
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = "OK",
                paymentStatus = 5,
                signature = "gateway-signature"
            });
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(handler, signature);

        var result = await client.ReverseAsync("ff41e84b7e33@HA");

        Assert.Equal("ff41e84b7e33@HA", result.PayId);
        Assert.Equal(0, result.ResultCode);
        Assert.Equal(5, result.PaymentStatus);
        Assert.Equal(HttpMethod.Put, handler.Request!.Method);
        Assert.Equal(
            "/api/v1.9/payment/reverse",
            handler.Request.RequestUri!.AbsolutePath);
        Assert.Equal(
            "application/json",
            handler.Request.Content!.Headers.ContentType!.MediaType);
        using var request = JsonDocument.Parse(handler.RequestBody);
        var root = request.RootElement;
        Assert.Equal(4, root.EnumerateObject().Count());
        Assert.Equal("M1MIPS0000", root.GetProperty("merchantId").GetString());
        Assert.Equal("ff41e84b7e33@HA", root.GetProperty("payId").GetString());
        Assert.Equal("20260701120000", root.GetProperty("dttm").GetString());
        Assert.Equal(
            "merchant-signature",
            root.GetProperty("signature").GetString());
        Assert.Equal(
            "M1MIPS0000|ff41e84b7e33@HA|20260701120000",
            Assert.Single(signature.SignedTexts));
        Assert.Equal(
            "ff41e84b7e33@HA|20260701120001|0|OK|5",
            Assert.Single(signature.VerifiedTexts));
    }

    [Theory]
    [InlineData(null, "20260701120001", "ff41e84b7e33@HA", false)]
    [InlineData("invalid", "20260701120001", "ff41e84b7e33@HA", false)]
    [InlineData("gateway-signature", "20260701114959", "ff41e84b7e33@HA", true)]
    [InlineData("gateway-signature", "20260701120001", "aa41e84b7e33", true)]
    public async Task ReverseAsync_RejectsUnsignedStaleOrWrongPaymentResponse(
        string? gatewaySignature,
        string dttm,
        string responsePayId,
        bool verificationResult)
    {
        var response = JsonSerializer.Serialize(
            new
            {
                payId = responsePayId,
                dttm,
                resultCode = 0,
                resultMessage = "OK",
                paymentStatus = 5,
                signature = gatewaySignature
            });
        var signature = new RecordingSignature
        {
            VerificationResult = verificationResult
        };
        var client = CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            }),
            signature);

        await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.ReverseAsync("ff41e84b7e33@HA"));

        Assert.Single(signature.VerifiedTexts);
    }

    [Fact]
    public async Task ReverseAsync_MalformedResponseFailsClosed()
    {
        var client = CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{not-json",
                    Encoding.UTF8,
                    "application/json")
            }),
            new RecordingSignature { VerificationResult = true });

        await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.ReverseAsync("ff41e84b7e33@HA"));
    }

    [Fact]
    public async Task ReverseAsync_NonSuccessResponseIsNeverTrusted()
    {
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(
            new RecordingHandler(
                new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent(
                        "{\"resultCode\":160,\"resultMessage\":\"Not reversible\"}",
                        Encoding.UTF8,
                        "application/json")
                }),
            signature);

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.ReverseAsync("ff41e84b7e33@HA"));

        Assert.Equal(HttpStatusCode.Conflict, exception.HttpStatusCode);
        Assert.Empty(signature.VerifiedTexts);
    }

    [Fact]
    public async Task ReverseAsync_TransportTimeoutAndCancellationFailClosed()
    {
        var transportClient = CreateClient(
            new ThrowingHandler(
                new HttpRequestException("network unavailable")),
            new RecordingSignature());
        var transport = await Assert.ThrowsAsync<CsobGatewayException>(
            () => transportClient.ReverseAsync("ff41e84b7e33@HA"));
        Assert.IsType<HttpRequestException>(transport.InnerException);

        var timeoutClient = CreateClient(
            new ThrowingHandler(new TaskCanceledException()),
            new RecordingSignature());
        var timeout = await Assert.ThrowsAsync<CsobGatewayException>(
            () => timeoutClient.ReverseAsync("ff41e84b7e33@HA"));
        Assert.IsType<TaskCanceledException>(timeout.InnerException);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancelledClient = CreateClient(
            new ThrowingHandler(new TaskCanceledException()),
            new RecordingSignature());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cancelledClient.ReverseAsync(
                "ff41e84b7e33@HA",
                cancellation.Token));
    }

    [Fact]
    public async Task RefundAsync_FullRefundOmitsAmountAndVerifiesConditionalResponseFields()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "ff41e84b7e33@HA",
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = "OK",
                paymentStatus = 10,
                authCode = "F7A23E",
                statusDetail = "refunded",
                signature = "gateway-signature"
            });
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(handler, signature);

        var result = await client.RefundAsync("ff41e84b7e33@HA");

        Assert.Equal("ff41e84b7e33@HA", result.PayId);
        Assert.Equal(0, result.ResultCode);
        Assert.Equal("OK", result.ResultMessage);
        Assert.Equal(10, result.PaymentStatus);
        Assert.Equal("F7A23E", result.AuthCode);
        Assert.Equal("refunded", result.StatusDetail);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(HttpMethod.Put, handler.Request!.Method);
        Assert.Equal(
            "/api/v1.9/payment/refund",
            handler.Request.RequestUri!.AbsolutePath);
        Assert.Equal(
            "application/json",
            handler.Request.Content!.Headers.ContentType!.MediaType);
        using var request = JsonDocument.Parse(handler.RequestBody);
        var root = request.RootElement;
        Assert.Equal(4, root.EnumerateObject().Count());
        Assert.Equal("M1MIPS0000", root.GetProperty("merchantId").GetString());
        Assert.Equal("ff41e84b7e33@HA", root.GetProperty("payId").GetString());
        Assert.Equal("20260701120000", root.GetProperty("dttm").GetString());
        Assert.False(root.TryGetProperty("amount", out _));
        Assert.Equal(
            "merchant-signature",
            root.GetProperty("signature").GetString());
        Assert.Equal(
            "M1MIPS0000|ff41e84b7e33@HA|20260701120000",
            Assert.Single(signature.SignedTexts));
        Assert.Equal(
            "ff41e84b7e33@HA|20260701120001|0|OK|10|F7A23E|refunded",
            Assert.Single(signature.VerifiedTexts));
    }

    [Fact]
    public async Task RefundAsync_PartialRefundUsesExactInvariantMinorUnits()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "ff41e84b7e33@HA",
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = "OK",
                paymentStatus = 9,
                signature = "gateway-signature"
            });
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(handler, signature);
        var originalCulture = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("cs-CZ");
            await client.RefundAsync("ff41e84b7e33@HA", 123456);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }

        using var request = JsonDocument.Parse(handler.RequestBody);
        var root = request.RootElement;
        Assert.Equal(5, root.EnumerateObject().Count());
        Assert.Equal(123456, root.GetProperty("amount").GetInt64());
        Assert.Equal(
            "M1MIPS0000|ff41e84b7e33@HA|20260701120000|123456",
            Assert.Single(signature.SignedTexts));
        Assert.Equal(
            "ff41e84b7e33@HA|20260701120001|0|OK|9",
            Assert.Single(signature.VerifiedTexts));
        Assert.DoesNotContain(
            "||",
            signature.SignedTexts[0],
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "||",
            signature.VerifiedTexts[0],
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task RefundAsync_RejectsNonPositiveAmountBeforeHttp(long amount)
    {
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK));
        var signature = new RecordingSignature();
        var client = CreateClient(handler, signature);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => client.RefundAsync("ff41e84b7e33@HA", amount));

        Assert.Null(handler.Request);
        Assert.Equal(0, handler.RequestCount);
        Assert.Empty(signature.SignedTexts);
    }

    [Fact]
    public async Task RefundAsync_RejectsInvalidPayIdBeforeHttp()
    {
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK));
        var signature = new RecordingSignature();
        var client = CreateClient(handler, signature);

        await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.RefundAsync("1234567890123456"));

        Assert.Null(handler.Request);
        Assert.Equal(0, handler.RequestCount);
        Assert.Empty(signature.SignedTexts);
    }

    [Fact]
    public async Task RefundAsync_DisabledGatewayFailsBeforeHttp()
    {
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK));
        var signature = new RecordingSignature();
        var client = CreateClient(
            handler,
            signature,
            isAvailable: false);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.RefundAsync("ff41e84b7e33@HA"));

        Assert.Null(handler.Request);
        Assert.Equal(0, handler.RequestCount);
        Assert.Empty(signature.SignedTexts);
    }

    [Fact]
    public async Task RefundAsync_ReturnsSignedNonzeroResultWithoutBusinessMapping()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "ff41e84b7e33@HA",
                dttm = "20260701120001",
                resultCode = 160,
                resultMessage = "Payment state does not allow refund",
                paymentStatus = 8,
                statusDetail = "not refundable",
                signature = "gateway-signature"
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            }),
            signature);

        var result = await client.RefundAsync("ff41e84b7e33@HA");

        Assert.Equal(160, result.ResultCode);
        Assert.Equal(8, result.PaymentStatus);
        Assert.Null(result.AuthCode);
        Assert.Equal("not refundable", result.StatusDetail);
        Assert.Equal(
            "ff41e84b7e33@HA|20260701120001|160|" +
            "Payment state does not allow refund|8|not refundable",
            Assert.Single(signature.VerifiedTexts));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-valid-signature")]
    public async Task RefundAsync_RejectsUnsignedOrInvalidlySignedResponse(
        string? gatewaySignature)
    {
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "ff41e84b7e33@HA",
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = "OK",
                paymentStatus = 10,
                signature = gatewaySignature
            });
        var signature = new RecordingSignature
        {
            VerificationResult = false
        };
        var client = CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            }),
            signature);

        await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.RefundAsync("ff41e84b7e33@HA"));

        Assert.Single(signature.VerifiedTexts);
    }

    [Fact]
    public async Task RefundAsync_RejectsCryptographicallyTamperedResponse()
    {
        using var cryptography = new CryptographicGatewayFixture();
        var gatewaySignature = cryptography.SignGateway(
            "ff41e84b7e33@HA|20260701120001|0|OK|10|F7A23E");
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "ff41e84b7e33@HA",
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = "OK",
                paymentStatus = 9,
                authCode = "F7A23E",
                signature = gatewaySignature
            });
        var client = CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            }),
            cryptography.Signature);

        await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.RefundAsync("ff41e84b7e33@HA"));
    }

    [Theory]
    [InlineData("20260701114959")]
    [InlineData("20260701121001")]
    public async Task RefundAsync_RejectsStaleOrFutureSignedResponse(
        string dttm)
    {
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "ff41e84b7e33@HA",
                dttm,
                resultCode = 0,
                resultMessage = "OK",
                paymentStatus = 10,
                signature = "gateway-signature"
            });
        var client = CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            }),
            new RecordingSignature { VerificationResult = true });

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.RefundAsync("ff41e84b7e33@HA"));

        Assert.Contains(
            "časové okno",
            exception.Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RefundAsync_RejectsSignedResponseForDifferentPayId()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "aa41e84b7e33",
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = "OK",
                paymentStatus = 10,
                signature = "gateway-signature"
            });
        var client = CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            }),
            new RecordingSignature { VerificationResult = true });

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.RefundAsync("ff41e84b7e33@HA"));

        Assert.Contains(
            "jiné platbě",
            exception.Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RefundAsync_RejectsMalformedJson()
    {
        var client = CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{not-json",
                    Encoding.UTF8,
                    "application/json")
            }),
            new RecordingSignature { VerificationResult = true });

        await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.RefundAsync("ff41e84b7e33@HA"));
    }

    [Fact]
    public async Task RefundAsync_RejectsCryptographicallyValidResponseMissingRequiredStatus()
    {
        using var cryptography = new CryptographicGatewayFixture();
        var gatewaySignature = cryptography.SignGateway(
            "ff41e84b7e33@HA|20260701120001|0|OK");
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "ff41e84b7e33@HA",
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = "OK",
                signature = gatewaySignature
            });
        var client = CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            }),
            cryptography.Signature);

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.RefundAsync("ff41e84b7e33@HA"));

        Assert.Contains(
            "stav platby",
            exception.Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RefundAsync_RejectsResponseMissingRequiredResultCode()
    {
        using var cryptography = new CryptographicGatewayFixture();
        var gatewaySignature = cryptography.SignGateway(
            "ff41e84b7e33@HA|20260701120001|0|OK|10");
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "ff41e84b7e33@HA",
                dttm = "20260701120001",
                resultMessage = "OK",
                paymentStatus = 10,
                signature = gatewaySignature
            });
        var client = CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            }),
            cryptography.Signature);

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.RefundAsync("ff41e84b7e33@HA"));

        Assert.Contains(
            "JSON",
            exception.Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RefundAsync_NonSuccessHttpResponseIsNeverTrusted()
    {
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(
            new RecordingHandler(
                new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent(
                        "{\"resultCode\":160,\"resultMessage\":\"Not refundable\"}",
                        Encoding.UTF8,
                        "application/json")
                }),
            signature);

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.RefundAsync("ff41e84b7e33@HA"));

        Assert.Equal(HttpStatusCode.Conflict, exception.HttpStatusCode);
        Assert.Empty(signature.VerifiedTexts);
    }

    [Fact]
    public async Task RefundAsync_TransportFailuresNeverIssueSecondPut()
    {
        var networkHandler = new ThrowingHandler(
            new HttpRequestException("network unavailable"));
        var networkClient = CreateClient(
            networkHandler,
            new RecordingSignature());
        var network = await Assert.ThrowsAsync<CsobGatewayException>(
            () => networkClient.RefundAsync("ff41e84b7e33@HA"));
        Assert.IsType<HttpRequestException>(network.InnerException);
        Assert.Equal(1, networkHandler.RequestCount);

        var timeoutHandler = new ThrowingHandler(
            new TaskCanceledException());
        var timeoutClient = CreateClient(
            timeoutHandler,
            new RecordingSignature());
        var timeout = await Assert.ThrowsAsync<CsobGatewayException>(
            () => timeoutClient.RefundAsync("ff41e84b7e33@HA"));
        Assert.IsType<TaskCanceledException>(timeout.InnerException);
        Assert.Equal(1, timeoutHandler.RequestCount);

        using var cancellation = new CancellationTokenSource();
        var cancellationHandler = new CancellingHandler(cancellation);
        var cancelledClient = CreateClient(
            cancellationHandler,
            new RecordingSignature());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cancelledClient.RefundAsync(
                "ff41e84b7e33@HA",
                cancellationToken: cancellation.Token));
        Assert.Equal(1, cancellationHandler.RequestCount);
    }

    [Fact]
    public async Task RefundAsync_UsesRealRsaSha256ForRequestAndResponseContract()
    {
        using var cryptography = new CryptographicGatewayFixture();
        const string responseText =
            "ff41e84b7e33@HA|20260701120001|0|OK|10|F7A23E|refunded";
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "ff41e84b7e33@HA",
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = "OK",
                paymentStatus = 10,
                authCode = "F7A23E",
                statusDetail = "refunded",
                signature = cryptography.SignGateway(responseText)
            });
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            });
        var client = CreateClient(handler, cryptography.Signature);

        var result = await client.RefundAsync(
            "ff41e84b7e33@HA",
            123456);

        Assert.Equal(0, result.ResultCode);
        using var request = JsonDocument.Parse(handler.RequestBody);
        var requestSignature = request.RootElement
            .GetProperty("signature")
            .GetString();
        Assert.True(cryptography.VerifyMerchant(
            "M1MIPS0000|ff41e84b7e33@HA|20260701120000|123456",
            requestSignature!));
    }

    [Fact]
    public async Task GetStatusAsync_RejectsInvalidGatewaySignature()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "ff41e84b7e33@HA",
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = "OK",
                paymentStatus = 7,
                authCode = "F7A23E",
                statusDetail = "detail",
                signature = "gateway-signature"
            });
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            });
        var signature = new RecordingSignature
        {
            VerificationResult = false
        };
        var client = CreateClient(handler, signature);

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.GetStatusAsync("ff41e84b7e33@HA"));

        Assert.Contains(
            "podpis",
            exception.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            "ff41e84b7e33@HA|20260701120001|0|OK|7|F7A23E|detail",
            Assert.Single(signature.VerifiedTexts));
    }

    [Fact]
    public async Task GetStatusAsync_NonSuccessHttpResponseIsNeverTreatedAsSigned()
    {
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(
                    "{\"resultCode\":110,\"resultMessage\":\"Wrong signature\"}",
                    Encoding.UTF8,
                    "application/json")
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(handler, signature);

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.GetStatusAsync("ff41e84b7e33@HA"));

        Assert.Null(exception.ResultCode);
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            exception.HttpStatusCode);
        Assert.Contains(
            "Neověřený diagnostický kód brány: 110",
            exception.Message,
            StringComparison.Ordinal);
        Assert.Empty(signature.VerifiedTexts);
    }


    [Fact]
    public async Task GetStatusAsync_RejectsSignedResponseForDifferentPayId()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "aa41e84b7e33",
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = "OK",
                paymentStatus = 7,
                signature = "gateway-signature"
            });
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(handler, signature);

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.GetStatusAsync("ff41e84b7e33"));

        Assert.Contains(
            "jiné platbě",
            exception.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Single(signature.VerifiedTexts);
    }

    [Fact]
    public async Task InitializeAsync_RejectsStaleSignedResponse()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "ff41e84b7e33@HA",
                dttm = "20260701114959",
                resultCode = 0,
                resultMessage = "OK",
                paymentStatus = 1,
                signature = "gateway-signature"
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            }),
            signature);

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.InitializeAsync(CreatePaymentInit()));

        Assert.Contains(
            "časové okno",
            exception.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Single(signature.VerifiedTexts);
    }

    [Fact]
    public async Task GetStatusAsync_RejectsFutureSignedResponse()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                payId = "ff41e84b7e33@HA",
                dttm = "20260701121001",
                resultCode = 0,
                resultMessage = "OK",
                paymentStatus = 1,
                signature = "gateway-signature"
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            }),
            signature);

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.GetStatusAsync("ff41e84b7e33@HA"));

        Assert.Contains(
            "časové okno",
            exception.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Single(signature.VerifiedTexts);
    }

    [Fact]
    public async Task EchoAsync_RejectsNonexistentSpringDstLocalTime()
    {
        var client = CreateEchoClient(
            "20260329023000",
            new DateTimeOffset(2026, 3, 29, 1, 30, 0, TimeSpan.Zero));

        await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.EchoAsync());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task EchoAsync_RejectsBothOccurrencesOfAmbiguousAutumnDstTime(
        int utcHour)
    {
        var client = CreateEchoClient(
            "20261025023000",
            new DateTimeOffset(2026, 10, 25, utcHour, 30, 0, TimeSpan.Zero));

        await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.EchoAsync());
    }

    [Fact]
    public async Task EchoAsync_RejectsOneHourReplayAcrossAutumnDstOverlap()
    {
        var client = CreateEchoClient(
            "20261025021500",
            new DateTimeOffset(2026, 10, 25, 1, 15, 0, TimeSpan.Zero));

        await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.EchoAsync());
    }

    [Theory]
    [InlineData("20260701115500", true)]
    [InlineData("20260701115459", false)]
    [InlineData("20260701120500", true)]
    [InlineData("20260701120501", false)]
    public async Task EchoAsync_EnforcesExactClockSkewBoundaries(
        string dttm,
        bool accepted)
    {
        var client = CreateEchoClient(dttm, CurrentTime);

        if (accepted)
        {
            await client.EchoAsync();
        }
        else
        {
            await Assert.ThrowsAsync<CsobGatewayException>(
                () => client.EchoAsync());
        }
    }

    [Fact]
    public async Task InitializeAsync_RejectsWhitespaceRewrittenSignedPayId()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                payId = " ff41e84b7e33 ",
                dttm = "20260701120001",
                resultCode = 0,
                resultMessage = "OK",
                paymentStatus = 1,
                signature = "gateway-signature"
            });
        var client = CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            }),
            new RecordingSignature { VerificationResult = true });

        await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.InitializeAsync(CreatePaymentInit()));
    }

    [Fact]
    public async Task GetStatusAsync_RejectsPayIdLongerThanProtocolLimit()
    {
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK));
        var client = CreateClient(
            handler,
            new RecordingSignature());

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.GetStatusAsync("1234567890123456"));

        Assert.Contains(
            "15",
            exception.Message,
            StringComparison.Ordinal);
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task EchoAsync_TransportFailureBecomesTypedGatewayFailure()
    {
        var handler = new ThrowingHandler(
            new HttpRequestException("network unavailable"));
        var client = CreateClient(
            handler,
            new RecordingSignature());

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.EchoAsync());

        Assert.Contains(
            "není dostupná",
            exception.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.IsType<HttpRequestException>(exception.InnerException);
    }

    [Fact]
    public async Task EchoAsync_TimeoutBecomesTypedGatewayFailure()
    {
        var handler = new ThrowingHandler(new TaskCanceledException());
        var client = CreateClient(
            handler,
            new RecordingSignature());

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.EchoAsync());

        Assert.Contains(
            "překročilo",
            exception.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.IsType<TaskCanceledException>(exception.InnerException);
    }


    [Fact]
    public async Task EchoAsync_CallerCancellationIsNotReclassifiedAsTimeout()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var handler = new ThrowingHandler(new TaskCanceledException());
        var client = CreateClient(
            handler,
            new RecordingSignature());

        await Assert.ThrowsAsync<TaskCanceledException>(
            () => client.EchoAsync(cancellation.Token));
    }

    [Fact]
    public async Task EchoAsync_InvalidSignedResponseStructureIsRejected()
    {
        var response = JsonSerializer.Serialize(
            new
            {
                dttm = "invalid",
                resultCode = 0,
                resultMessage = "OK",
                signature = "gateway-signature"
            });
        var handler = new RecordingHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            });
        var signature = new RecordingSignature
        {
            VerificationResult = true
        };
        var client = CreateClient(handler, signature);

        var exception = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.EchoAsync());

        Assert.Contains(
            "strukturu",
            exception.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Empty(signature.VerifiedTexts);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public async Task GetVerifiedStatusAsync_CapturesSignedPaidObservationAndExactTimes(int status)
    {
        using var crypto = new CryptographicGatewayFixture();
        var receivedAt = CurrentTime.AddSeconds(2);
        var verifiedAt = CurrentTime.AddSeconds(3);
        var handler = SignedStatusHandler(crypto.SignGateway, paymentStatus: status);
        var client = CreateClient(
            handler, crypto.Signature,
            timeProvider: new SequenceTimeProvider(CurrentTime, receivedAt, verifiedAt));

        var observation = await client.GetVerifiedStatusAsync("testpayid001");

        Assert.Equal("testpayid001", observation.ProviderReference);
        Assert.Equal(0, observation.ResultCode);
        Assert.Equal(status, observation.PaymentStatus);
        Assert.Equal("20260701120001", observation.ResponseDttm);
        Assert.Equal(CurrentTime, observation.RequestStartedAt);
        Assert.Equal(receivedAt, observation.ResponseReceivedAt);
        Assert.Equal(verifiedAt, observation.VerifiedAt);
        var expectedIdentity = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            "csob\nv1.9\nhttps://iapi.iplatebnibrana.csob.cz/\nM1MIPS0000")));
        Assert.Equal(expectedIdentity, observation.GatewayIdentity);
        Assert.Equal(crypto.GatewayKeyFingerprint, observation.GatewayKeyFingerprint);

        var paid = Assert.IsType<CsobVerifiedPaidStatus>(observation.GetPaidEvidence());
        Assert.Equal(
            new CsobVerifiedPaidStatus(
                "testpayid001", (CsobPaidStatus)status, "20260701120001", CurrentTime, receivedAt,
                verifiedAt, expectedIdentity, crypto.GatewayKeyFingerprint),
            paid);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(HttpMethod.Get, handler.Request?.Method);
    }

    [Theory]
    [InlineData(0, 6)]
    [InlineData(130, 6)]
    [InlineData(0, 9)]
    [InlineData(0, 10)]
    [InlineData(150, 8)]
    public async Task GetVerifiedStatusAsync_CapturesNonPaidStatusWithoutPaidEvidence(int code, int status)
    {
        using var crypto = new CryptographicGatewayFixture();
        var handler = SignedStatusHandler(crypto.SignGateway, resultCode: code, paymentStatus: status);
        var client = CreateClient(handler, crypto.Signature);

        var observation = await client.GetVerifiedStatusAsync("testpayid001");

        Assert.Equal(code, observation.ResultCode);
        Assert.Equal(status, observation.PaymentStatus);
        Assert.Equal("testpayid001", observation.ProviderReference);
        Assert.Equal("20260701120001", observation.ResponseDttm);
        Assert.Equal(crypto.GatewayKeyFingerprint, observation.GatewayKeyFingerprint);
        Assert.Null(observation.GetPaidEvidence());
        Assert.Equal(1, handler.RequestCount);
    }

    [Theory]
    [InlineData("tampered", "podpis")]
    [InlineData("other-payid", "jiné platbě")]
    [InlineData("stale", "časové okno")]
    [InlineData("future", "časové okno")]
    [InlineData("non-success-http", "nebylo úspěšně")]
    public async Task GetVerifiedStatusAsync_RejectsUntrustedEvidence(string failure, string diagnostic)
    {
        using var crypto = new CryptographicGatewayFixture();
        var handler = SignedStatusHandler(
            text => crypto.SignGateway(failure == "tampered" ? text + "|changed" : text),
            payId: failure == "other-payid" ? "othertestpayid" : "testpayid001",
            dttm: failure switch
            {
                "stale" => "20260701115459",
                "future" => "20260701120501",
                _ => "20260701120001"
            },
            httpStatus: failure == "non-success-http" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
        var client = CreateClient(handler, crypto.Signature);

        var error = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.GetVerifiedStatusAsync("testpayid001"));

        Assert.Contains(diagnostic, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task GetVerifiedStatusAsync_RejectsBackwardClockAfterReceivingResponse()
    {
        using var crypto = new CryptographicGatewayFixture();
        var handler = SignedStatusHandler(crypto.SignGateway);
        var client = CreateClient(
            handler, crypto.Signature,
            timeProvider: new SequenceTimeProvider(CurrentTime, CurrentTime.AddSeconds(2), CurrentTime.AddSeconds(1)));

        var error = await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.GetVerifiedStatusAsync("testpayid001"));

        Assert.Contains("nejsou v pořadí", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task GetVerifiedStatusAsync_RequiresRealVerifierWhileOrdinaryStatusKeepsItsContract()
    {
        var handler = SignedStatusHandler(_ => "test-verifier-placeholder");
        var client = CreateClient(handler, new RecordingSignature { VerificationResult = true });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetVerifiedStatusAsync("testpayid001"));
        Assert.Equal(0, handler.RequestCount);

        var status = await client.GetStatusAsync("testpayid001");

        Assert.Equal(new CsobPaymentStatusResult("testpayid001", 0, "OK", 7, null, null), status);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task GetVerifiedStatusAsync_RejectsMismatchedHttpClientEnvironmentBeforeRequest()
    {
        using var crypto = new CryptographicGatewayFixture();
        var handler = SignedStatusHandler(crypto.SignGateway);
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://other-gateway.invalid/")
        };
        var client = new CsobGatewayClient(
            httpClient, crypto.Configuration, new CsobGatewayAvailability(true),
            crypto.Signature, new FixedTimeProvider(CurrentTime));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetVerifiedStatusAsync("testpayid001"));
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task GetVerifiedStatusAsync_FingerprintsTheImportedKeyAfterPemRotation()
    {
        using var crypto = new CryptographicGatewayFixture();
        using var rotatedKey = RSA.Create(2048);
        File.WriteAllText(crypto.Configuration.GatewayPublicKeyPath, rotatedKey.ExportSubjectPublicKeyInfoPem());
        using var rotatedVerifier = new CsobGatewaySignature(crypto.Configuration);
        var originalClient = CreateClient(SignedStatusHandler(crypto.SignGateway), crypto.Signature);
        var rotatedClient = CreateClient(
            SignedStatusHandler(text => Convert.ToBase64String(rotatedKey.SignData(
                Encoding.UTF8.GetBytes(text), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))),
            rotatedVerifier);

        var originalObservation = await originalClient.GetVerifiedStatusAsync("testpayid001");
        var rotatedObservation = await rotatedClient.GetVerifiedStatusAsync("testpayid001");

        Assert.Equal(crypto.GatewayKeyFingerprint, originalObservation.GatewayKeyFingerprint);
        Assert.Equal(
            Convert.ToHexStringLower(SHA256.HashData(rotatedKey.ExportSubjectPublicKeyInfo())),
            rotatedObservation.GatewayKeyFingerprint);
        Assert.NotEqual(originalObservation.GatewayKeyFingerprint, rotatedObservation.GatewayKeyFingerprint);
        Assert.Equal(originalObservation.GatewayIdentity, rotatedObservation.GatewayIdentity);
        var wrongKeyClient = CreateClient(SignedStatusHandler(crypto.SignGateway), rotatedVerifier);
        await Assert.ThrowsAsync<CsobGatewayException>(() => wrongKeyClient.GetVerifiedStatusAsync("testpayid001"));
    }

    [Fact]
    public async Task GetVerifiedStatusAsync_ConfigurationIdentityBindsMerchantAndApiEnvironment()
    {
        using var crypto = new CryptographicGatewayFixture();
        var clients = new[]
        {
            CreateClient(SignedStatusHandler(crypto.SignGateway), crypto.Signature, configuration: crypto.Configuration),
            CreateClient(SignedStatusHandler(crypto.SignGateway), crypto.Signature,
                configuration: crypto.Configuration with { MerchantId = "M1MIPS0001" }),
            CreateClient(SignedStatusHandler(crypto.SignGateway), crypto.Signature,
                configuration: crypto.Configuration with { ApiBaseUri = CsobGatewayConfiguration.ProductionApiBaseUri })
        };

        var observations = await Task.WhenAll(clients.Select(client => client.GetVerifiedStatusAsync("testpayid001")));

        Assert.Equal(3, observations.Select(item => item.GatewayIdentity).Distinct().Count());
        Assert.All(observations, item => Assert.Equal(crypto.GatewayKeyFingerprint, item.GatewayKeyFingerprint));
    }

    private static RecordingHandler SignedStatusHandler(
        Func<string, string> sign,
        string payId = "testpayid001",
        string dttm = "20260701120001",
        int resultCode = 0,
        int paymentStatus = 7,
        HttpStatusCode httpStatus = HttpStatusCode.OK)
    {
        var signed = FormattableString.Invariant($"{payId}|{dttm}|{resultCode}|OK|{paymentStatus}");
        return new RecordingHandler(new HttpResponseMessage(httpStatus)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    payId,
                    dttm,
                    resultCode,
                    resultMessage = "OK",
                    paymentStatus,
                    signature = sign(signed)
                }),
                Encoding.UTF8,
                "application/json")
        });
    }

    private sealed class SequenceTimeProvider(params DateTimeOffset[] timestamps) : TimeProvider
    {
        private readonly Queue<DateTimeOffset> _timestamps = new(timestamps);

        public override DateTimeOffset GetUtcNow() => _timestamps.Dequeue();
    }

    [Theory]
    [InlineData("success")]
    [InlineData("http-error")]
    [InlineData("timeout")]
    [InlineData("transport-error")]
    public async Task RegisteredHttpClient_DoesNotLogSensitiveRequestPath(
        string outcome)
    {
        const string payId = "testpay123456";
        const string signatureMarker = "merchant-signature";
        using var capture = new CapturingLoggerProvider();
        using var handler = new LogProbeHandler(outcome, payId);
        var services = new ServiceCollection();
        services.AddLogging(builder => builder
            .ClearProviders()
            .SetMinimumLevel(LogLevel.Trace)
            .AddProvider(capture));
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(CurrentTime));
        services.AddCsobPaymentGateway(
            new CsobGatewayConfiguration(
                Enabled: true,
                CsobGatewayConfiguration.SandboxApiBaseUri,
                "M1MIPS0000",
                "unused-private-key",
                "unused-public-key",
                new Uri("https://shop.example.com/payments/csob/return"),
                900,
                TimeSpan.FromSeconds(30)));
        services.AddSingleton<ICsobGatewaySignature>(
            new RecordingSignature { VerificationResult = true });
        services.AddHttpClient<ICsobGatewayClient, CsobGatewayClient>()
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<ICsobGatewayClient>();
        if (outcome == "success")
        {
            var result = await client.GetStatusAsync(payId);
            Assert.Equal(payId, result.PayId);
            Assert.Equal(0, result.ResultCode);
        }
        else
        {
            await Assert.ThrowsAsync<CsobGatewayException>(
                () => client.GetStatusAsync(payId));
        }

        Assert.Equal(1, handler.RequestCount);
        Assert.Contains(payId, handler.RequestPath, StringComparison.Ordinal);
        Assert.Contains(signatureMarker, handler.RequestPath, StringComparison.Ordinal);
        Assert.NotEmpty(capture.Entries);
        Assert.DoesNotContain(capture.Entries,
            entry => entry.Contains(payId, StringComparison.Ordinal));
        Assert.DoesNotContain(capture.Entries,
            entry => entry.Contains(signatureMarker, StringComparison.Ordinal));
        Assert.DoesNotContain(capture.Entries,
            entry => entry.Contains("M1MIPS0000", StringComparison.Ordinal));
        Assert.Contains(capture.Entries,
            entry => entry.Contains("CSOB HTTP", StringComparison.Ordinal));
        var diagnostic = outcome switch
        {
            "success" => "status 200",
            "http-error" => "status 502",
            "timeout" => "cancelled-or-timeout",
            "transport-error" => "transport-error",
            _ => throw new ArgumentOutOfRangeException(nameof(outcome))
        };
        Assert.Contains(capture.Entries,
            entry => entry.Contains(diagnostic, StringComparison.Ordinal));
    }

    private sealed class LogProbeHandler(string outcome, string payId)
        : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public string RequestPath { get; private set; } = string.Empty;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            RequestPath = request.RequestUri!.AbsolutePath;
            return outcome switch
            {
                "success" => Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            JsonSerializer.Serialize(new
                            {
                                payId,
                                dttm = "20260701120001",
                                resultCode = 0,
                                resultMessage = "OK",
                                paymentStatus = 1,
                                signature = "gateway-signature"
                            }),
                            Encoding.UTF8, "application/json")
                    }),
                "http-error" => Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.BadGateway)
                    {
                        Content = new StringContent("{}", Encoding.UTF8,
                            "application/json")
                    }),
                "timeout" => Task.FromException<HttpResponseMessage>(
                    new TaskCanceledException("Synthetic timeout")),
                "transport-error" => Task.FromException<HttpResponseMessage>(
                    new HttpRequestException("Synthetic transport error")),
                _ => throw new ArgumentOutOfRangeException(nameof(outcome))
            };
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) =>
            new CapturingLogger(Entries);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<string> entries)
            : ILogger
        {
            public bool IsEnabled(LogLevel logLevel) => true;

            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                CaptureState(state);
                return null;
            }

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                entries.Enqueue(formatter(state, exception));
                CaptureState(state);
                if (exception is not null)
                {
                    entries.Enqueue(exception.ToString());
                }
            }

            private void CaptureState<TState>(TState state)
            {
                entries.Enqueue(state?.ToString() ?? string.Empty);
                if (state is IEnumerable<KeyValuePair<string, object?>> values)
                {
                    foreach (var value in values)
                    {
                        entries.Enqueue(value.Value?.ToString() ?? string.Empty);
                    }
                }
            }
        }
    }

    [Fact]
    public async Task RegisteredVerifiedHttpClient_PreservesVerificationWithoutLoggingRequestPath()
    {
        const string payId = "testpayid001";
        using var crypto = new CryptographicGatewayFixture();
        using var capture = new CapturingLoggerProvider();
        using var handler = SignedStatusHandler(crypto.SignGateway, payId: payId);
        var services = new ServiceCollection();
        services.AddLogging(builder => builder
            .ClearProviders()
            .SetMinimumLevel(LogLevel.Trace)
            .AddProvider(capture));
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(CurrentTime));
        services.AddCsobPaymentGateway(crypto.Configuration);
        services.AddSingleton<ICsobGatewaySignature>(crypto.Signature);
        services.AddHttpClient<ICsobGatewayClient, CsobGatewayClient>()
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<ICsobVerifiedStatusClient>();
        var observation = await client.GetVerifiedStatusAsync(payId, CancellationToken.None);

        Assert.Equal(payId, observation.ProviderReference);
        Assert.Equal(crypto.GatewayKeyFingerprint, observation.GatewayKeyFingerprint);
        Assert.NotNull(observation.GetPaidEvidence());
        Assert.Equal(1, handler.RequestCount);
        var path = handler.Request!.RequestUri!.AbsolutePath;
        var encodedSignature = path.Split('/')[^1];
        var decodedSignature = Uri.UnescapeDataString(encodedSignature);
        Assert.NotEmpty(encodedSignature);
        Assert.Contains(capture.Entries,
            entry => entry.Contains("CSOB HTTP", StringComparison.Ordinal));
        Assert.DoesNotContain(capture.Entries,
            entry => entry.Contains(payId, StringComparison.Ordinal) ||
                entry.Contains(crypto.Configuration.MerchantId, StringComparison.Ordinal) ||
                entry.Contains(encodedSignature, StringComparison.Ordinal) ||
                entry.Contains(decodedSignature, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, 9)]
    [InlineData(null, 10)]
    [InlineData(2500L, 9)]
    [InlineData(2500L, 10)]
    public async Task RefundWithObservationAsync_BindsDirectRequestAndVerifiedReply(
        long? amount, int status)
    {
        using var crypto = new CryptographicGatewayFixture();
        using var handler = SignedStatusHandler(
            crypto.SignGateway, paymentStatus: status);
        var receivedAt = CurrentTime.AddSeconds(2);
        var verifiedAt = CurrentTime.AddSeconds(3);
        var client = CreateClient(
            handler, crypto.Signature,
            timeProvider: new SequenceTimeProvider(CurrentTime, receivedAt, verifiedAt));

        var observation = await client.RefundWithObservationAsync("testpayid001", amount);

        Assert.Equal("testpayid001", observation.Result.PayId);
        Assert.Equal(0, observation.Result.ResultCode);
        Assert.Equal(status, observation.Result.PaymentStatus);
        Assert.Equal(amount, observation.RequestedAmountMinorUnits);
        Assert.Equal("20260701120000", observation.RequestDttm);
        Assert.Equal("20260701120001", observation.ResponseDttm);
        Assert.Equal(CurrentTime, observation.RequestStartedAt);
        Assert.Equal(receivedAt, observation.ResponseReceivedAt);
        Assert.Equal(verifiedAt, observation.VerifiedAt);
        Assert.Equal(crypto.GatewayKeyFingerprint, observation.GatewayKeyFingerprint);
        var expectedIdentity = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            "csob\nv1.9\nhttps://iapi.iplatebnibrana.csob.cz/\nM1MIPS0000")));
        Assert.Equal(expectedIdentity, observation.GatewayIdentity);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(HttpMethod.Put, handler.Request!.Method);
        using var json = JsonDocument.Parse(handler.RequestBody);
        var request = json.RootElement;
        Assert.Equal("testpayid001", request.GetProperty("payId").GetString());
        if (amount.HasValue)
        {
            Assert.Equal(amount.Value, request.GetProperty("amount").GetInt64());
        }
        else
        {
            Assert.False(request.TryGetProperty("amount", out _));
        }
    }

    [Fact]
    public async Task RefundWithObservationAsync_RejectsUntrustedVerifierBeforeSending()
    {
        using var handler = SignedStatusHandler(_ => "synthetic");
        var client = CreateClient(handler, new RecordingSignature { VerificationResult = true });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.RefundWithObservationAsync("testpayid001", 2500));
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task RefundWithObservationAsync_RejectsWrongSignatureWithoutRepeating()
    {
        using var crypto = new CryptographicGatewayFixture();
        using var wrong = new CryptographicGatewayFixture();
        using var handler = SignedStatusHandler(wrong.SignGateway, paymentStatus: 10);
        var client = CreateClient(handler, crypto.Signature);

        await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.RefundWithObservationAsync("testpayid001", 2500));
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task RefundWithObservationAsync_RejectsWrongPaymentWithoutRepeating()
    {
        using var crypto = new CryptographicGatewayFixture();
        using var handler = SignedStatusHandler(
            crypto.SignGateway, payId: "otherpay0001", paymentStatus: 10);
        var client = CreateClient(handler, crypto.Signature);

        await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.RefundWithObservationAsync("testpayid001", 2500));
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task RefundWithObservationAsync_RejectsBackwardVerificationClock()
    {
        using var crypto = new CryptographicGatewayFixture();
        using var handler = SignedStatusHandler(crypto.SignGateway, paymentStatus: 10);
        var client = CreateClient(
            handler, crypto.Signature,
            timeProvider: new SequenceTimeProvider(
                CurrentTime, CurrentTime.AddSeconds(2), CurrentTime.AddSeconds(1)));

        await Assert.ThrowsAsync<CsobGatewayException>(
            () => client.RefundWithObservationAsync("testpayid001", 2500));
        Assert.Equal(1, handler.RequestCount);
    }

    private static CsobGatewayClient CreateClient(
        HttpMessageHandler handler,
        ICsobGatewaySignature signature,
        DateTimeOffset? currentTime = null,
        bool isAvailable = true,
        TimeProvider? timeProvider = null,
        CsobGatewayConfiguration? configuration = null)
    {
        configuration ??= new CsobGatewayConfiguration(
            Enabled: true,
            CsobGatewayConfiguration.SandboxApiBaseUri,
            "M1MIPS0000",
            "unused-private-key",
            "unused-public-key",
            new Uri("https://shop.example.com/payments/csob/return"),
            900,
            TimeSpan.FromSeconds(30));
        var httpClient = new HttpClient(handler)
        {
            BaseAddress = configuration.ApiBaseUri
        };

        return new CsobGatewayClient(
            httpClient,
            configuration,
            new CsobGatewayAvailability(isAvailable),
            signature,
            timeProvider ?? new FixedTimeProvider(currentTime ?? CurrentTime));
    }

    private static CsobGatewayClient CreateEchoClient(
        string dttm,
        DateTimeOffset currentTime)
    {
        var response = JsonSerializer.Serialize(
            new
            {
                dttm,
                resultCode = 0,
                resultMessage = "OK",
                signature = "gateway-signature"
            });

        return CreateClient(
            new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response,
                    Encoding.UTF8,
                    "application/json")
            }),
            new RecordingSignature { VerificationResult = true },
            currentTime);
    }

    private static CsobPaymentInit CreatePaymentInit() =>
        new(
            "5547",
            123400,
            [new CsobPaymentCartItem("Kredit", 1, 123400)],
            Convert.ToBase64String([1, 2, 3]));

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _currentTime;

        public FixedTimeProvider(DateTimeOffset currentTime)
        {
            _currentTime = currentTime;
        }

        public override DateTimeOffset GetUtcNow() => _currentTime;
    }

    private sealed class RecordingSignature : ICsobGatewaySignature
    {
        public List<string> SignedTexts { get; } = [];

        public List<string> VerifiedTexts { get; } = [];

        public bool VerificationResult { get; init; }

        public string Sign(string textToSign)
        {
            SignedTexts.Add(textToSign);
            return "merchant-signature";
        }

        public bool Verify(string textToSign, string signature)
        {
            VerifiedTexts.Add(textToSign);
            return VerificationResult;
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly Exception _exception;

        public ThrowingHandler(Exception exception)
        {
            _exception = exception;
        }

        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromException<HttpResponseMessage>(_exception);
        }
    }

    private sealed class CancellingHandler : HttpMessageHandler
    {
        private readonly CancellationTokenSource _cancellation;

        public CancellingHandler(CancellationTokenSource cancellation)
        {
            _cancellation = cancellation;
        }

        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            _cancellation.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(
                cancellationToken);
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly HttpResponseMessage _response;

        public RecordingHandler(HttpResponseMessage response)
        {
            _response = response;
        }

        public HttpRequestMessage? Request { get; private set; }

        public string RequestBody { get; private set; } = string.Empty;

        public int RequestCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            Request = request;
            RequestBody = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return _response;
        }
    }

    private sealed class CryptographicGatewayFixture : IDisposable
    {
        private readonly string _directory = Path.Combine(
            Path.GetTempPath(),
            $"fua-pay-refund-crypto-{Guid.NewGuid():N}");
        private readonly RSA _merchant = RSA.Create(2048);
        private readonly RSA _gateway = RSA.Create(2048);

        public CryptographicGatewayFixture()
        {
            Directory.CreateDirectory(_directory);
            var merchantPrivateKeyPath = Path.Combine(
                _directory,
                "merchant-private.pem");
            var gatewayPublicKeyPath = Path.Combine(
                _directory,
                "gateway-public.pem");
            File.WriteAllText(
                merchantPrivateKeyPath,
                _merchant.ExportPkcs8PrivateKeyPem());
            File.WriteAllText(
                gatewayPublicKeyPath,
                _gateway.ExportSubjectPublicKeyInfoPem());
            Configuration = new CsobGatewayConfiguration(
                Enabled: true,
                CsobGatewayConfiguration.SandboxApiBaseUri,
                "M1MIPS0000",
                merchantPrivateKeyPath,
                gatewayPublicKeyPath,
                new Uri("https://shop.example.com/payments/csob/return"),
                900,
                TimeSpan.FromSeconds(30));
            Signature = new CsobGatewaySignature(Configuration);
        }

        public CsobGatewaySignature Signature { get; }

        public CsobGatewayConfiguration Configuration { get; }

        public string GatewayKeyFingerprint =>
            Convert.ToHexStringLower(SHA256.HashData(_gateway.ExportSubjectPublicKeyInfo()));

        public string SignGateway(string text) =>
            Convert.ToBase64String(
                _gateway.SignData(
                    Encoding.UTF8.GetBytes(text),
                    HashAlgorithmName.SHA256,
                    RSASignaturePadding.Pkcs1));

        public bool VerifyMerchant(string text, string signature) =>
            _merchant.VerifyData(
                Encoding.UTF8.GetBytes(text),
                Convert.FromBase64String(signature),
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);

        public void Dispose()
        {
            Signature.Dispose();
            _merchant.Dispose();
            _gateway.Dispose();

            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
    }
}
