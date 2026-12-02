using System.Globalization;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Options;

namespace Middt.Identity.Journeys;

/// <summary>
/// Per account limits for e-mail codes. A journey only allows a few guesses, but anyone can start any number of
/// journeys: without a limit that spans them a 6 digit code can be guessed (and a mailbox flooded). Counters live in
/// <see cref="IDistributedCache"/> – shared between instances when the host registers one (Redis), per process otherwise.
/// </summary>
internal sealed class EmailCodeThrottle(IDistributedCache cache, IOptions<MiddtIdentityOptions> options, TimeProvider time)
{
    /// <summary>Counts a code about to be sent; false when the account already got too many in the window.</summary>
    public async Task<bool> TryIssueAsync(string userId, CancellationToken cancellationToken) =>
        await IncrementAsync("issue", userId, cancellationToken) <= options.Value.MaxEmailCodesPerAccount;

    /// <summary>True when the account used up its wrong codes: verification is refused until the window ends.</summary>
    public async Task<bool> IsBlockedAsync(string userId, CancellationToken cancellationToken) =>
        await ReadAsync("fail", userId, cancellationToken) >= options.Value.MaxEmailCodeFailuresPerAccount;

    public Task RegisterFailureAsync(string userId, CancellationToken cancellationToken) =>
        IncrementAsync("fail", userId, cancellationToken);

    private static string Key(string kind, string userId) => $"middt-idp:email-code:{kind}:{userId}";

    private async Task<(int Count, DateTimeOffset Start)> ReadEntryAsync(string kind, string userId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var text = await cache.GetStringAsync(Key(kind, userId), cancellationToken);
        if (text?.Split('|') is [var countText, var startText]
            && int.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            && long.TryParse(startText, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && new DateTimeOffset(ticks, TimeSpan.Zero) is var start
            && now - start < options.Value.EmailCodeThrottleWindow
            && now >= start)
        {
            return (count, start);
        }

        return (0, now);
    }

    private async Task<int> ReadAsync(string kind, string userId, CancellationToken cancellationToken) =>
        (await ReadEntryAsync(kind, userId, cancellationToken)).Count;

    private async Task<int> IncrementAsync(string kind, string userId, CancellationToken cancellationToken)
    {
        // Read-modify-write: concurrent requests can under-count by a few, which only loosens the limit slightly.
        var (count, start) = await ReadEntryAsync(kind, userId, cancellationToken);
        count++;
        await cache.SetStringAsync(
            Key(kind, userId),
            string.Create(CultureInfo.InvariantCulture, $"{count}|{start.UtcTicks}"),
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = options.Value.EmailCodeThrottleWindow },
            cancellationToken);
        return count;
    }
}
