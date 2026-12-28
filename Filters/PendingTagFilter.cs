using Gelato.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Gelato.Filters;

/// <summary>
/// Keeps Gelato's own marks (<see cref="PendingSearchTitles.Tag"/> and the
/// <see cref="PrivateSearchTitles"/> owner tags) on a title a write action replaces.
/// </summary>
/// <remarks>
/// Clients never see the marks (DtoServiceDecorator leaves them out of the DTO, GelatoItemRepository
/// out of the filters' tag lists), and a write saves the DTO it was given, whose tags replace the
/// item's: editing or refreshing a hidden title would list it. The marks are captured before the
/// action runs and restored on the item afterwards, whether the write path drops them or not.
/// </remarks>
public sealed class PendingTagFilter(
    ILibraryManager libraryManager,
    IItemPersistenceService persistence
) : IAsyncActionFilter
{
    /// <summary>Actions that can rewrite an item's tags: the metadata editor's save and refresh.</summary>
    private static readonly HashSet<string> WriteActionNames = new(
        StringComparer.OrdinalIgnoreCase
    ) { "UpdateItem", "RefreshItem" };

    public async Task OnActionExecutionAsync(ActionExecutingContext ctx, ActionExecutionDelegate next)
    {
        string[] marks = [];
        if (
            WriteActionNames.Contains(ctx.GetActionName() ?? string.Empty)
            && ctx.TryGetRouteGuid(out var id)
            && libraryManager.GetItemById(id) is { } item
        )
        {
            marks = [.. (item.Tags ?? []).Where(PendingTagMarks.IsMarkOrPending)];

            if (
                ctx.GetActionName() == "UpdateItem"
                && ctx.ActionArguments.TryGetValue("request", out var body)
                && body is BaseItemDto { Tags: { } tags } request
            )
            {
                request.Tags =
                [
                    .. tags.Where(t => !marks.Contains(t, StringComparer.OrdinalIgnoreCase)),
                    .. marks,
                ];
            }
        }

        await next();

        if (marks.Length == 0 || !ctx.TryGetRouteGuid(out var refreshedId))
            return;

        // A refresh re-saves the item from its providers, which carry no Gelato marks; put the
        // missing ones back without touching anything else the refresh wrote.
        if (libraryManager.GetItemById(refreshedId) is not { } refreshed)
            return;
        var current = refreshed.Tags ?? [];
        var missing = marks.Where(t => !current.Contains(t, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (missing.Length == 0)
            return;

        refreshed.Tags = [.. current, .. missing];
        persistence.SaveItems([refreshed], CancellationToken.None);
        libraryManager.RegisterItem(refreshed);
    }
}

internal static class PendingTagMarks
{
    public static bool IsMarkOrPending(string tag) =>
        PrivateSearchTitles.IsMark(tag)
        || tag.Equals(PendingSearchTitles.Tag, StringComparison.OrdinalIgnoreCase);
}
