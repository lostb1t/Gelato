using Gelato.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Gelato.Filters;

/// <summary>
/// Keeps <see cref="PendingSearchTitles.Tag"/> on a title the metadata editor saves.
/// </summary>
/// <remarks>
/// Clients never see the mark (DtoServiceDecorator leaves it out of the DTO, GelatoItemRepository
/// out of the filters' tag lists), and the editor saves the DTO it was given, whose tags replace
/// the item's: editing a hidden title would list it and keep it from being removed.
/// </remarks>
public sealed class PendingTagFilter(ILibraryManager libraryManager) : IAsyncActionFilter
{
    public Task OnActionExecutionAsync(ActionExecutingContext ctx, ActionExecutionDelegate next)
    {
        if (
            ctx.GetActionName() == "UpdateItem"
            && ctx.TryGetRouteGuid(out var id)
            && ctx.ActionArguments.TryGetValue("request", out var body)
            && body is BaseItemDto { Tags: { } tags } request
            && libraryManager.GetItemById(id) is { } item
        )
        {
            // Gelato's marks, the private title's owners included, are kept as the item has them.
            string[] marks =
            [
                .. (item.Tags ?? []).Where(t =>
                    PrivateSearchTitles.IsMark(t)
                    || t.Equals(PendingSearchTitles.Tag, StringComparison.OrdinalIgnoreCase)
                ),
            ];
            if (marks.Length > 0)
                request.Tags =
                [
                    .. tags.Where(t => !marks.Contains(t, StringComparer.OrdinalIgnoreCase)),
                    .. marks,
                ];
        }

        return next();
    }
}
