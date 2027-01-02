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

    public static void Restore(BaseItem item)
    {
        var scope = Current.Value;
        if (scope is null || scope.Id != item.Id || !scope.Active)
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