namespace Kenny.Core.Access;

/// <summary>
/// Limits failed sign-in attempts per client address and per username (docs/design.md, "Sign-in and access"):
/// after <see cref="UserLimit"/> failures for a username, or <see cref="ClientLimit"/> from one address, within
/// <see cref="Window"/>, further attempts are refused until the oldest failure leaves the window. Kept in memory:
/// a restart forgets it, which is acceptable for a home network.
/// </summary>
public sealed class SignInThrottle(TimeProvider time)
{
    public const int UserLimit = 5;
    public const int ClientLimit = 20;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    readonly Lock _lock = new();
    readonly Dictionary<string, Queue<DateTimeOffset>> _failures = new(StringComparer.Ordinal);

    public bool IsBlocked(string client, string username)
    {
        lock (_lock)
        {
            Prune();
            return Count(ClientKey(client)) >= ClientLimit || Count(UserKey(username)) >= UserLimit;
        }
    }

    public void Failed(string client, string username)
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            foreach (var key in new[] { ClientKey(client), UserKey(username) })
            {
                if (!_failures.TryGetValue(key, out var queue))
                    _failures[key] = queue = new Queue<DateTimeOffset>();
                queue.Enqueue(now);
            }
        }
    }

    /// <summary>A successful sign-in clears the username's failures; the address keeps its count.</summary>
    public void Succeeded(string username)
    {
        lock (_lock)
            _failures.Remove(UserKey(username));
    }

    int Count(string key) => _failures.TryGetValue(key, out var queue) ? queue.Count : 0;

    void Prune()
    {
        var oldest = time.GetUtcNow() - Window;
        foreach (var (key, queue) in _failures.ToList())
        {
            while (queue.Count > 0 && queue.Peek() <= oldest)
                queue.Dequeue();
            if (queue.Count == 0)
                _failures.Remove(key);
        }
    }

    static string ClientKey(string client) => "c:" + client;

    static string UserKey(string username) => "u:" + username.ToUpperInvariant();
}
