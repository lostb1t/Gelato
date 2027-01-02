using Gelato.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Gelato.Filters;

/// <summary>
/// Keeps Gelato's own marks (<see cref="PendingSearchTitles.Tag"/> and the
/// <see cref="PrivateSearchTitles"/> owner tags) on a title the metadata editor saves.
/// </summary>
/// <remarks>
/// Clients never see the marks (DtoServiceDecorator leaves them out of the DTO, GelatoItemRepository
/// out of the filters' tag lists), and a write saves the DTO it was given, whose tags replace the
/// item's: editing a hidden title would list it. Provider refreshes are handled separately at
/// the persistence boundary, because the refresh action only queues background work.
/// </remarks>
public sealed class PendingTagFilter(ILibraryManager libraryManager) : IAsyncActionFilter
{
    public Task OnActionExecutionAsync(ActionExecutingContext ctx, ActionExecutionDelegate next)
    {
        if (
            ctx.GetActionName() == "UpdateItem"
            && ctx.TryGetRouteGuid(out var id)
            && libraryManager.GetItemById(id) is { } item
            && ctx.ActionArguments.TryGetValue("request", out var body)
            && body is BaseItemDto { Tags: { } tags } request
        )
        {
            request.Tags =
            [
                .. tags.Where(t => !PendingTagMarks.IsMarkOrPending(t)),
                .. (item.Tags ?? []).Where(PendingTagMarks.IsMarkOrPending),
            ];
        }

        return next();
    }
}

internal static class PendingTagMarks
{
    public static bool IsMarkOrPending(string tag) =>
        PrivateSearchTitles.IsMark(tag)
        || tag.Equals(PendingSearchTitles.Tag, StringComparison.OrdinalIgnoreCase);
}
