using Microsoft.AspNetCore.Http;

namespace Gelato.Decorators;

/// <summary>
/// A search's library matches on their way through Jellyfin's item listing. The listing applies
/// the request's user, scope and filters to them, and <see cref="GelatoItemRepository"/> answers it
/// with no items and leaves the ids here: a broad term matches thousands, too many to load for one
/// page.
/// </summary>
public sealed class SearchListing
{
    private SearchListing(IReadOnlyCollection<Guid> candidates)
    {
        // An array of its own also when it is empty: it is what tells the listing's query.
        Candidates = new Guid[candidates.Count];
        candidates.ToArray().CopyTo(Candidates, 0);
    }

    /// <summary>The ids the request has to list for its query to be recognised, this very array.</summary>
    public Guid[] Candidates { get; }

    /// <summary>The matches the request lists, in its order. Null while nothing listed them.</summary>
    public IReadOnlyList<Guid>? Ids { get; set; }

    /// <summary>The request's next listing of <see cref="Candidates"/> reads ids alone.</summary>
    public static SearchListing Begin(HttpContext ctx, IReadOnlyCollection<Guid> candidates)
    {
        var listing = new SearchListing(candidates);
        ctx.Items[typeof(SearchListing)] = listing;
        return listing;
    }

    /// <summary>The request's listing if it asks for these ids and has none yet.</summary>
    public static SearchListing? Find(HttpContext ctx, Guid[] itemIds) =>
        ctx.Items[typeof(SearchListing)] is SearchListing { Ids: null } listing
        && ReferenceEquals(listing.Candidates, itemIds)
            ? listing
            : null;
}
