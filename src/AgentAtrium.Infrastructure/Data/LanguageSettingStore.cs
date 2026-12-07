using AgentAtrium.Core.Localization;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Infrastructure.Data;

/// <summary>
/// Reads and writes the one durable language row. The row is the operator's choice for the whole
/// installation, so the supervisor can render prompts in that language without a browser and a
/// restart keeps the last choice. The last read value is cached, so prompt rendering does not hit
/// the database on every call.
/// </summary>
public sealed class LanguageSettingStore : ILanguageSettingSource
{
    private readonly IDbContextFactory<AtriumDbContext> _factory;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _cached;

    public LanguageSettingStore(IDbContextFactory<AtriumDbContext> factory, TimeProvider time)
    {
        _factory = factory;
        _time = time;
    }

    /// <inheritdoc />
    public async Task<string> GetLanguageAsync(CancellationToken cancellationToken = default)
    {
        if (_cached is { } cached)
        {
            return cached;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_cached is { } raced)
            {
                return raced;
            }

            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            var row = await db.LanguageSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(setting => setting.Id == LanguageSetting.SingletonId, cancellationToken);

            _cached = AtriumLanguages.Normalize(row?.Language) ?? AtriumLanguages.Default;
            return _cached;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Persists a supported language and returns the normalized code. An unsupported value is
    /// rejected instead of being silently stored as English.
    /// </summary>
    public async Task<string> SetLanguageAsync(string language, CancellationToken cancellationToken = default)
    {
        var normalized = AtriumLanguages.Normalize(language)
            ?? throw new ArgumentException(
                $"'{language}' is not a supported language. Use one of: {string.Join(", ", AtriumLanguages.Supported)}.",
                nameof(language));

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            var row = await db.LanguageSettings
                .FirstOrDefaultAsync(setting => setting.Id == LanguageSetting.SingletonId, cancellationToken);

            if (row is null)
            {
                db.LanguageSettings.Add(new LanguageSetting
                {
                    Id = LanguageSetting.SingletonId,
                    Language = normalized,
                    UpdatedAt = _time.GetUtcNow()
                });
            }
            else
            {
                row.Language = normalized;
                row.UpdatedAt = _time.GetUtcNow();
            }

            await db.SaveChangesAsync(cancellationToken);
            _cached = normalized;
            return normalized;
        }
        finally
        {
            _gate.Release();
        }
    }
}
