using Gelato.Decorators;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;

namespace Gelato.Services;

/// <summary>Serializes ownership/pending mutations with the refresh database write, not the provider call.</summary>
internal static class SearchTitleMarks
{
    // Keep gates only while in use. The reference count includes threads waiting to enter.
    private static readonly Dictionary<Guid, (object Gate, int Users)> Gates = [];

    public static IDisposable Enter(Guid id)
    {
        object gate;
        lock (Gates)
        {
            (gate, var users) = Gates.TryGetValue(id, out var entry) ? entry : (new object(), 0);
            Gates[id] = (gate, users + 1);
        }
        Monitor.Enter(gate);
        return new Held(id, gate);
    }

    private sealed class Held(Guid id, object gate) : IDisposable
    {
        public void Dispose()
        {
            Monitor.Exit(gate);
            lock (Gates)
            {
                var entry = Gates[id];
                if (entry.Users == 1)
                    Gates.Remove(id);
                else
                    Gates[id] = (gate, entry.Users - 1);
            }
        }
    }

    // Use the persisted row for both decisions and the save, so stale items cannot lose owners
    // or overwrite ordinary metadata. Never recreate a row that disappeared in the meantime.
    public static bool Change(
        Guid id,
        ILibraryManager library,
        IItemPersistenceService persistence,
        Func<BaseItem, string[]?> change,
        BaseItem? caller = null)
    {
        using var held = Enter(id);
        if (library.RetrieveItem(id) is not { } saved)
            return false;

        var tags = change(saved);
        if (tags is not null)
        {
            saved.Tags = tags;
            // An explicit change can run inside a provider's async scope. Do not restore the old
            // marks over this intentional write.
            using (MetadataRefreshMarks.EnterExplicitWrite())
                persistence.SaveItems([saved], CancellationToken.None);
            // Existing references should see the committed marks too, without replacing their
            // other metadata (a provider may still be working on one of them).
            if (library.GetItemById(id) is { } cached)
                cached.Tags = [.. (cached.Tags ?? []).Where(t => !Filters.PendingTagMarks.IsMarkOrPending(t)),
                    .. saved.Tags.Where(Filters.PendingTagMarks.IsMarkOrPending)];
            library.RegisterItem(saved);
        }
        if (caller is not null)
            caller.Tags = [.. (caller.Tags ?? []).Where(t => !Filters.PendingTagMarks.IsMarkOrPending(t)),
                .. (saved.Tags ?? []).Where(Filters.PendingTagMarks.IsMarkOrPending)];
        return tags is not null;
    }
}
