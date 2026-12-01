using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace GeminiBenefitTool
{
    internal sealed class RateLimitException : Exception
    {
        public DateTimeOffset? RetryAtUtc { get; }

        public RateLimitException(string apiName, DateTimeOffset? retryAtUtc)
            : base($"[{apiName}] HTTP 429: rate limit exceeded")
        {
            RetryAtUtc = retryAtUtc;
        }
    }

    internal sealed class RateLimitPolicy
    {
        private int _consecutiveLimits;
        public DateTimeOffset RetryAtUtc { get; private set; } = DateTimeOffset.MinValue;

        public static void InspectResponse(HttpResponseMessage response, string apiName)
        {
            if ((int)response.StatusCode != 429) return;
            DateTimeOffset? retryAt = null;
            try
            {
                var header = response.Headers.RetryAfter;
                if (header?.Delta != null)
                    retryAt = DateTimeOffset.UtcNow.Add(header.Delta.Value);
                else if (header?.Date != null)
                    retryAt = header.Date.Value;
            }
            catch (FormatException) { } // Invalid header: use local backoff.
            catch (ArgumentOutOfRangeException) { }
            throw new RateLimitException(apiName, retryAt);
        }

        public TimeSpan RegisterLimit(DateTimeOffset now, DateTimeOffset? serverRetryAt, int jitterMilliseconds)
        {
            if (jitterMilliseconds < 0 || jitterMilliseconds > 3000)
                throw new ArgumentOutOfRangeException(nameof(jitterMilliseconds));
            int seconds = 15 * (1 << Math.Min(_consecutiveLimits, 3));
            _consecutiveLimits = Math.Min(_consecutiveLimits + 1, 4);
            var deadline = now.AddSeconds(seconds);
            if (serverRetryAt.HasValue && serverRetryAt.Value > deadline)
                deadline = serverRetryAt.Value;
            deadline = deadline.AddMilliseconds(jitterMilliseconds);
            if (deadline > RetryAtUtc) RetryAtUtc = deadline;
            return RetryAtUtc - now;
        }

        public async Task WaitAsync(CancellationToken cancellationToken)
        {
            // Short chunks also support Retry-After dates beyond Task.Delay's range.
            while (RetryAtUtc > DateTimeOffset.UtcNow)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = RetryAtUtc - DateTimeOffset.UtcNow;
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(remaining.TotalMilliseconds, 1000)), cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        public void Reset()
        {
            _consecutiveLimits = 0;
            RetryAtUtc = DateTimeOffset.MinValue;
        }
    }
}
