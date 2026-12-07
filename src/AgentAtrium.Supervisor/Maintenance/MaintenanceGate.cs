namespace AgentAtrium.Supervisor;

/// <summary>
/// In-memory claim gate for a deployment drain. The durable project loop rows are the source of
/// truth, but a supervisor tick can already be past its row read when the drain starts; this flag
/// closes that race immediately and blocks claims for every project, including one whose loop row
/// a human starts during the drain.
/// </summary>
public sealed class MaintenanceGate
{
    private volatile bool _claimsBlocked;

    /// <summary>Whether the supervisor must not claim work or advance a review gate.</summary>
    public bool ClaimsBlocked => _claimsBlocked;

    /// <summary>Blocks claims before the durable loops are paused.</summary>
    public void BlockClaims() => _claimsBlocked = true;

    /// <summary>Allows claims again after the deploy outcome is known.</summary>
    public void AllowClaims() => _claimsBlocked = false;
}
