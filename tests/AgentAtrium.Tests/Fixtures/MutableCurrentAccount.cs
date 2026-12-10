using AgentAtrium.Web.Services;

namespace AgentAtrium.Tests.Fixtures;

/// <summary>
/// A current-account seam for endpoint and component tests that drive two different signed-in
/// accounts through one host. Production resolves the cookie/circuit identity instead.
/// </summary>
internal sealed class MutableCurrentAccount(Guid? accountId = null) : ICurrentAccount
{
    public Guid? AccountId { get; set; } = accountId;

    public bool IsMachine { get; set; }

    public Task<CurrentAccountIdentity?> GetAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<CurrentAccountIdentity?>(
            AccountId is { } accountId
                ? new CurrentAccountIdentity(accountId, IsMachine)
                : IsMachine
                    ? new CurrentAccountIdentity(null, IsMachine: true)
                    : null);
}
