using Microsoft.Extensions.Logging;
using StatusRelay.Core.Storage;

namespace StatusRelay.Core.Polling;

/// <summary>A database row that says which running copy of StatusRelay is the active one.</summary>
public interface ILeaseStore
{
    /// <summary>
    /// Takes or renews the lease for this holder until now + duration. Fails, returning false, while another holder's
    /// lease hasn't run out. "Now" is the database's clock, shared by every copy, unless <paramref name="at"/> is given.
    /// </summary>
    Task<bool> TryHoldLeaseAsync(string holder, TimeSpan duration, CancellationToken ct, DateTimeOffset? at = null);
}

/// <summary>
/// Lets only one copy of StatusRelay poll, check advisories and send alerts when several share a database, for
/// example while a rolling deployment briefly runs the old and new copy side by side. The others stay on standby,
/// serving the dashboard and API, and take over within <see cref="Duration"/> if the active copy stops.
/// </summary>
public sealed class InstanceLease(ILeaseStore store, TimeProvider clock, ILogger<InstanceLease> logger)
{
    /// <summary>How long a lease lasts without being renewed.</summary>
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(30);

    /// <summary>A lease younger than this is used as it is, so a busy loop doesn't write to the database each time.</summary>
    private static readonly TimeSpan RenewAfter = TimeSpan.FromSeconds(10);

    // Only letters and digits, so it is safe inside the SQL LIKE pattern that recognises our own lease.
    private readonly string _holder = Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _heldUntil = DateTimeOffset.MinValue;
    private bool? _wasActive;

    /// <summary>Whether this copy holds the lease right now.</summary>
    public bool IsActive => clock.GetUtcNow() < _heldUntil;

    /// <summary>True when this copy is the active one, taking or renewing the lease as needed.</summary>
    public async Task<bool> HoldAsync(CancellationToken ct)
    {
        if (Fresh()) return true;
        await _gate.WaitAsync(ct);
        try
        {
            if (Fresh()) return true;
            var now = clock.GetUtcNow();
            bool held;
            try
            {
                // Expiry is judged by the database's clock; this copy's own clock only times when to renew.
                held = await store.TryHoldLeaseAsync(_holder, Duration, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Without the database nothing useful can happen anyway; standing down is the safe side.
                logger.LogWarning("Could not check which copy of StatusRelay is active: {Message}", ex.Message);
                held = false;
            }

            _heldUntil = held ? now + Duration : DateTimeOffset.MinValue;
            if (held != _wasActive)
            {
                if (held) logger.LogInformation("This copy of StatusRelay is now the active one: it polls providers and sends alerts.");
                else logger.LogWarning("Another copy of StatusRelay is active on this database. This one is on standby: it serves the dashboard but doesn't poll or send.");
                _wasActive = held;
            }
            return held;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool Fresh() => _heldUntil != DateTimeOffset.MinValue && clock.GetUtcNow() < _heldUntil - (Duration - RenewAfter);
}
