using System.Data.Common;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using FuaPay.Web.Modules.Payments.Infrastructure.Csob;

using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FuaPay.DatabaseTests;

// All traffic terminates in this in-memory handler. Keys are generated for this
// fixture only; none of these tests make a real bank request.
internal sealed class SyntheticSignedRefundGateway : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"fua-refund-evidence-{Guid.NewGuid():N}");
    private readonly RSA _merchantKey = RSA.Create(2048);
    private readonly RSA _gatewayKey = RSA.Create(2048);
    private readonly CsobGatewaySignature _signature;
    private readonly HttpClient _http;
    private readonly Bank _bank;

    internal SyntheticSignedRefundGateway(string payId, long? amount, DateTimeOffset now,
        Action? afterRefund = null, bool invalidRefundSignature = false,
        Func<CancellationToken, Task>? beforeRefundResponse = null)
    {
        Directory.CreateDirectory(_directory);
        var merchantPath = Path.Combine(_directory, "merchant.pem");
        var gatewayPath = Path.Combine(_directory, "gateway.pem");
        File.WriteAllText(merchantPath, _merchantKey.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(gatewayPath, _gatewayKey.ExportSubjectPublicKeyInfoPem());
        var configuration = new CsobGatewayConfiguration(
            true, CsobGatewayConfiguration.SandboxApiBaseUri, "M1MIPS0000",
            merchantPath, gatewayPath, new Uri("https://shop.example.test/return"),
            900, TimeSpan.FromSeconds(10));
        _signature = new CsobGatewaySignature(configuration);
        _bank = new Bank(payId, amount, _merchantKey, _gatewayKey, afterRefund, invalidRefundSignature, beforeRefundResponse);
        _http = new HttpClient(_bank) { BaseAddress = configuration.ApiBaseUri };
        Client = new CsobGatewayClient(_http, configuration, new CsobGatewayAvailability(true),
            _signature, new FixedClock(now));
    }

    internal CsobGatewayClient Client { get; }
    internal int ReverseCalls => _bank.ReverseCalls;
    internal int RefundCalls => _bank.RefundCalls;
    internal int StatusCalls => _bank.StatusCalls;

    public void Dispose()
    {
        _http.Dispose();
        _signature.Dispose();
        _merchantKey.Dispose();
        _gatewayKey.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Bank(string payId, long? amount, RSA merchantKey, RSA gatewayKey,
        Action? afterRefund, bool invalidRefundSignature, Func<CancellationToken, Task>? beforeRefundResponse) : HttpMessageHandler
    {
        internal int ReverseCalls { get; private set; }
        internal int RefundCalls { get; private set; }
        internal int StatusCalls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal("payment", path[2]);
            var operation = path[3];
            string dttm;
            int code;
            int status;
            string message;
            string merchant;
            string signedRequest;
            string requestSignature;

            if (operation == "status")
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                StatusCalls++;
                merchant = Uri.UnescapeDataString(path[4]);
                Assert.Equal(payId, Uri.UnescapeDataString(path[5]));
                dttm = Uri.UnescapeDataString(path[6]);
                requestSignature = Uri.UnescapeDataString(path[7]);
                signedRequest = string.Join('|', merchant, payId, dttm);
                code = 0;
                status = 10;
                message = "OK";
            }
            else
            {
                Assert.Equal(HttpMethod.Put, request.Method);
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var json = document.RootElement;
                merchant = json.GetProperty("merchantId").GetString()!;
                Assert.Equal(payId, json.GetProperty("payId").GetString());
                dttm = json.GetProperty("dttm").GetString()!;
                requestSignature = json.GetProperty("signature").GetString()!;
                signedRequest = string.Join('|', merchant, payId, dttm);
                if (operation == "reverse")
                {
                    ReverseCalls++;
                    Assert.False(json.TryGetProperty("amount", out _));
                    code = 150;
                    status = 8;
                    message = "Payment already settled";
                }
                else
                {
                    Assert.Equal("refund", operation);
                    RefundCalls++;
                    if (amount.HasValue)
                    {
                        Assert.Equal(amount.Value, json.GetProperty("amount").GetInt64());
                        signedRequest += FormattableString.Invariant($"|{amount.Value}");
                    }
                    else
                    {
                        Assert.False(json.TryGetProperty("amount", out _));
                    }

                    code = 0;
                    status = 10;
                    message = "OK";
                }
            }

            Assert.Equal("M1MIPS0000", merchant);
            Assert.True(merchantKey.VerifyData(Encoding.UTF8.GetBytes(signedRequest),
                Convert.FromBase64String(requestSignature), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

            var signedResponse = FormattableString.Invariant($"{payId}|{dttm}|{code}|{message}|{status}");
            var signature = Convert.ToBase64String(gatewayKey.SignData(
                Encoding.UTF8.GetBytes(signedResponse), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            if (operation == "refund")
            {
                if (invalidRefundSignature)
                {
                    signature = Convert.ToBase64String(new byte[256]);
                }

                if (beforeRefundResponse is not null)
                {
                    await beforeRefundResponse(cancellationToken);
                }

                afterRefund?.Invoke();
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    payId,
                    dttm,
                    resultCode = code,
                    resultMessage = message,
                    paymentStatus = status,
                    signature
                }), Encoding.UTF8, "application/json")
            };
        }
    }
}

internal sealed class RefundCommitFault(string mode) : DbTransactionInterceptor
{
    private bool _armed;
    private int _commits;
    internal int Injections { get; private set; }

    internal void Arm() => _armed = true;

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        if (mode.StartsWith("before-", StringComparison.Ordinal))
        {
            Probe();
        }

        return ValueTask.FromResult(result);
    }

    public override Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (mode.StartsWith("after-", StringComparison.Ordinal))
        {
            Probe();
        }

        return Task.CompletedTask;
    }

    private void Probe()
    {
        if (!_armed)
        {
            return;
        }

        var target = mode.EndsWith("-evidence", StringComparison.Ordinal) ? 1 : 2;
        if (++_commits == target)
        {
            _armed = false;
            Injections++;
            throw new IOException("Synthetic refund commit fault.");
        }
    }
}
