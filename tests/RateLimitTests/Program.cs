using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AsusApi;
using GeminiBenefitTool;

internal static class Program
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static RateLimitException Limited(string header, string body = "{}")
    {
        using var response = new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent(body) };
        if (header != null) response.Headers.TryAddWithoutValidation("Retry-After", header);
        try { StandaloneRuntime.GuardHttpResponseBody(response, "Test"); }
        catch (RateLimitException ex) { return ex; }
        throw new Exception("Patched DLL did not report HTTP 429");
    }

    private static async Task Main()
    {
        StandaloneRuntime.ResponseObserver = RateLimitPolicy.InspectResponse;
        var now = DateTimeOffset.UtcNow;
        var delta = Limited("300", "{\"Content\":\"encrypted\"}");
        Check(delta.RetryAtUtc >= now.AddSeconds(300), "Delta Retry-After was lost");
        var future = now.AddMinutes(20);
        var dated = Limited(future.ToString("R"));
        Check(Math.Abs((dated.RetryAtUtc.Value - future).TotalSeconds) < 1, "HTTP-date Retry-After was lost");
        Check(Limited(null).RetryAtUtc == null, "Missing header must fall back");
        Check(Limited("invalid").RetryAtUtc == null, "Malformed header must fall back");
        Check(Limited("-10").RetryAtUtc == null, "Negative header must fall back");
        var policy = new RateLimitPolicy();
        foreach (int seconds in new[] { 15, 30, 60, 120, 120 })
            Check(policy.RegisterLimit(now, null, 0) == TimeSpan.FromSeconds(seconds), "Backoff progression/cap incorrect");
        policy.Reset();
        Check(policy.RegisterLimit(now, now.AddHours(2), 1000) == TimeSpan.FromSeconds(7201), "Must not cap server Retry-After");
        policy.Reset();
        Check(policy.RegisterLimit(now, now.AddMinutes(-1), 3000) == TimeSpan.FromSeconds(18), "Past date must use fallback with jitter");
        policy.Reset();
        Check(policy.RegisterLimit(now, now.AddSeconds(1), 0) == TimeSpan.FromSeconds(15), "Short header must not reduce backoff");
        policy.Reset();
        policy.RegisterLimit(now, now.AddHours(1), 0);
        policy.RegisterLimit(now.AddSeconds(1), null, 0);
        Check(policy.RetryAtUtc == now.AddHours(1), "A later response must not shorten an existing cooldown");
        using (var cts = new CancellationTokenSource())
        {
            var waiting = policy.WaitAsync(cts.Token);
            cts.Cancel();
            try { await waiting; throw new Exception("Cancelled cooldown completed normally"); }
            catch (OperationCanceledException) { }
        }
        policy.Reset();
        Check(policy.RetryAtUtc == DateTimeOffset.MinValue, "Reset did not clear cooldown");
        await policy.WaitAsync(CancellationToken.None);
        using (var success = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Content\":\"value\"}") })
            Check(StandaloneRuntime.GuardHttpResponseBody(success, "Test").Contains("value"), "Successful responses changed");
        using (var forbidden = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{}") })
        {
            try { StandaloneRuntime.GuardHttpResponseBody(forbidden, "Test"); throw new Exception("Expected HTTP failure"); }
            catch (InvalidOperationException) { }
        }
        Console.WriteLine("PASS: real patched HTTP guard, Retry-After, backoff, reset, cancellation, and non-429 responses.");
    }
}
