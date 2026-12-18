using System.Text.Json;
using ConexyAI.DbContext;
using ConexyAI.Service.Payments;
using Microsoft.EntityFrameworkCore;

// Local merchant simulator. Capture exactly the outbound request; never contact an actual shop.
internal sealed class FakeYooKassa : IYooKassaClient
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (string Body, YooKassaPayment Payment)> _keys = new();
    private readonly Dictionary<string, YooKassaPayment> _payments = new();
    public bool IsConfigured => true;
    public bool SeedExisting { get; init; } = true;
    public string Status { get; set; } = "pending";
    public Func<YooKassaPayment, YooKassaPayment>? Transform { get; set; }
    public TaskCompletionSource? WaitForBothPosts { get; init; }
    public bool LoseNextResponse { get; set; }
    public bool SearchIncomplete { get; set; }
    public int Posts { get; private set; }
    public int Searches { get; private set; }
    public int UniqueInvoices { get { lock (_gate) return _keys.Count; } }
    public string? LastReturnUrl { get; private set; }
    public YooKassaPayment LastIssued { get { lock (_gate) return _keys.Values.Last().Payment; } }

    // Older v9 grant tests start with already-issued merchant/local invoice pairs.
    // New checkout tests set SeedExisting=false and the fake knows nothing about the database.
    public FakeYooKassa Seed(DbConexy db)
    {
        foreach (var p in db.Payments.AsNoTracking().Where(p => p.ProviderPaymentId != "").ToList())
            _payments.TryAdd(p.ProviderPaymentId, new(p.ProviderPaymentId, Status, null, p.AmountRub, "RUB",
                new Dictionary<string, string> { ["paymentId"] = p.Id.ToString(), ["userId"] = p.UserId.ToString(), ["planId"] = p.PlanId }));
        return this;
    }

    public async Task<YooKassaPayment> CreatePaymentAsync(YooKassaPaymentRequest request, string key, CancellationToken ct = default)
    {
        YooKassaPayment issued;
        lock (_gate)
        {
            Posts++;
            LastReturnUrl = request.ReturnUrl;
            var body = JsonSerializer.Serialize(request);
            if (!_keys.TryGetValue(key, out var saved))
            {
                var id = Guid.NewGuid().ToString();
                issued = new(id, "pending", "https://pay.example/" + id, request.AmountRub, "RUB",
                    new Dictionary<string, string>(request.Metadata));
                _keys.Add(key, (body, issued));
                _payments.Add(id, issued);
            }
            else
            {
                TestRegistry.Assert(saved.Body == body, "a repeat must have exactly the initial receipt, URL, amount and metadata");
                issued = saved.Payment; // repeated POST may return the original, not the current, state
            }
            if (Posts >= 2) WaitForBothPosts?.TrySetResult();
            if (LoseNextResponse)
            {
                LoseNextResponse = false;
                throw new HttpRequestException("simulated lost create response");
            }
        }
        if (WaitForBothPosts is not null) await WaitForBothPosts.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        return issued;
    }

    public Task<YooKassaPayment?> GetPaymentAsync(string id, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(_payments.TryGetValue(id, out var p) ? (Transform?.Invoke(p) ?? p) : null);
    }

    public Task<YooKassaPayment?> FindByLocalOrderAsync(Guid id, DateTime fromUtc, DateTime untilUtc, CancellationToken ct)
    {
        lock (_gate)
        {
            Searches++;
            if (SearchIncomplete) throw new CheckoutReviewException(id);
            return Task.FromResult(_payments.Values.SingleOrDefault(p => p.Metadata!["paymentId"] == id.ToString()));
        }
    }
}
