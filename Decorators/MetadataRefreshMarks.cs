using Gelato.Filters;
using MediaBrowser.Controller.Entities;

namespace Gelato.Decorators;

/// <summary>Preserves internal tags on the first database write of an asynchronous provider refresh.</summary>
internal static class MetadataRefreshMarks
{
    private static readonly AsyncLocal<Scope?> Current = new();

    public static IDisposable Enter(Guid id)
    {
        var scope = new Scope(id, Current.Value);
        Current.Value = scope;
        return scope;
    }

    // Synchronous explicit saves can be reentrant from the refresh's execution context.
    [ThreadStatic]
    private static int _explicitWrites;

    public static IDisposable EnterExplicitWrite()
    {
        _explicitWrites++;
        return new ExplicitWrite();
    }

    private sealed class ExplicitWrite : IDisposable
    {
        public void Dispose() => _explicitWrites--;
    }

    public static bool AppliesTo(BaseItem item) =>
        _explicitWrites == 0 && Current.Value is { Active: true } scope && scope.Id == item.Id;

    public static void Restore(BaseItem item)
    {
        if (!AppliesTo(item))
            return;

        // The stored row, not the cached item or a snapshot taken before the refresh, is
        // authoritative: a title may have been shared or deliberately released while awaiting
        // a provider. Only replace internal marks; keep the provider's ordinary tags.
        if (BaseItem.LibraryManager.RetrieveItem(item.Id) is not { } saved)
            return;

        item.Tags = [.. (item.Tags ?? []).Where(t => !PendingTagMarks.IsMarkOrPending(t)),
            .. (saved.Tags ?? []).Where(PendingTagMarks.IsMarkOrPending)];
    }

    private sealed class Scope(Guid id, Scope? previous) : IDisposable
    {
        public Guid Id { get; } = id;
        public volatile bool Active = true;

        public void Dispose()
        {
            Active = false;
            Current.Value = previous;
        }
    }
}
