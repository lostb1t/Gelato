using Gelato.Decorators;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Gelato.Services;

/// <summary>
/// The chapters of a Gelato movie or episode: those of the version listed first for the user.
/// </summary>
/// <remarks>
/// Chapters are stored with the stream row whose file has them. The first version is listed under
/// the movie's own id, and clients take its chapters from the movie, which has none stored.
/// </remarks>
public sealed class FirstVersionChapters(
    IDbContextFactory<JellyfinDbContext> dbFactory,
    ItemIdLookup idLookup,
    IUserDataManager userDataManager,
    IHttpContextAccessor http,
    ChapterNames names,
    ChapterPictures pictures,
    Lazy<IMediaSourceManager> mediaSources
)
{
    /// <summary>
    /// Fills the chapters of the Gelato movies and episodes that have none of their own. A few
    /// queries for a whole list. A first version without chapters leaves its title without: another
    /// version may be another cut. Chapters that are only numbered get their names from a version
    /// with the same ones, those of a stream row asked for by itself too.
    /// </summary>
    public void Fill(IReadOnlyList<(BaseItemDto Dto, BaseItem Item)> titles, User? user)
    {
        var filled = FillTitles(titles, user);
        var rows = titles
            .Where(t => t.Item is Video { PrimaryVersionId: not null } row && row.IsStreamRow())
            .ToList();
        foreach (var (dto, row) in rows.Where(t => t.Dto.Chapters is { Count: > 0 }))
            pictures.Tag(((Video)row).PrimaryVersionId!.Value, row.Id, dto.Chapters);
        names.Borrow(
            [
                .. filled
                    .Concat(rows)
                    .Where(t => t.Dto.Chapters is { Count: > 0 })
                    .Select(t => new ChapterNames.Version(
                        ((Video)t.Item).PrimaryVersionId ?? t.Item.Id,
                        t.Item.GetPreferredMetadataLanguage(),
                        t.Dto.Chapters
                    )),
            ]
        );
    }

    /// <summary>The titles whose chapters are a version's.</summary>
    private List<(BaseItemDto Dto, BaseItem Item)> FillTitles(
        IReadOnlyList<(BaseItemDto Dto, BaseItem Item)> titles,
        User? user
    )
    {
        var videos = titles
            .Where(t =>
                t.Dto.Chapters is not { Count: > 0 }
                && t.Item is Video { PrimaryVersionId: null } video
                && video.IsGelatoPlaybackItem()
                && !video.IsStreamRow()
                && !video.IsNotInLibrary()
            )
            .Select(t => (t.Dto, Video: (Video)t.Item))
            .ToList();
        if (videos.Count == 0)
            return [];

        // The answer lists the versions most of the time: the first one is at hand.
        var first = new Dictionary<Guid, MediaSourceInfo>();
        foreach (var (dto, video) in videos)
        {
            if (dto.MediaSources is { Length: > 0 } sources)
                first[video.Id] = sources[0];
        }

        var unlisted = videos
            .Select(v => v.Video)
            .Where(v => !first.ContainsKey(v.Id))
            .DistinctBy(v => v.Id)
            .ToList();
        var rows = FindFirst(unlisted, user, first);

        // Gelato's sources name their row in the ETag, a file merged in is its own item.
        foreach (var (titleId, source) in first)
        {
            if (Guid.TryParse(source.ETag, out var row))
                rows[titleId] = [row];
            if (Guid.TryParse(source.Id, out var id) && id != titleId)
                rows[titleId] = [.. rows.GetValueOrDefault(titleId, []), id];
        }

        var chapters = Read(rows.Values.SelectMany(ids => ids).Distinct().ToList());
        foreach (var (dto, video) in videos)
        {
            foreach (var id in rows.GetValueOrDefault(video.Id, []))
            {
                if (chapters.TryGetValue(id, out var found))
                {
                    dto.Chapters = [.. found];
                    pictures.Tag(video.Id, id, found);
                    break;
                }
            }
        }

        return videos.ConvertAll(v => (v.Dto, (BaseItem)v.Video));
    }

    /// <summary>
    /// The first version of titles whose versions the answer does not list, in the order of the
    /// version list. One that is rare in a list and takes more to sort (part way through, or with a
    /// file merged in by hand) has its list built, into <paramref name="listed"/>.
    /// </summary>
    private Dictionary<Guid, Guid[]> FindFirst(
        List<Video> titles,
        User? user,
        Dictionary<Guid, MediaSourceInfo> listed
    )
    {
        var found = new Dictionary<Guid, Guid[]>();
        if (titles.Count == 0)
            return found;

        var owners = idLookup.VersionOwners(titles.Select(t => t.Id).ToList());
        titles = titles.Where(t => owners.ContainsKey(t.Id)).ToList();
        if (titles.Count == 0)
            return found;

        var userData = user is null ? null : userDataManager.GetUserDataBatch(titles, user);
        var simple = new List<Video>();
        foreach (var title in titles)
        {
            if (
                owners[title.Id].HasOtherVersions
                || userData?.GetValueOrDefault(title.Id) is { PlaybackPositionTicks: > 0 }
            )
            {
                if (
                    mediaSources.Value.GetStaticMediaSources(title, false, user) is
                    { Count: > 0 } sources
                )
                    listed[title.Id] = sources[0];
            }
            else
            {
                simple.Add(title);
            }
        }

        if (mediaSources.Value is not MediaSourceManagerDecorator decorator)
            return found;

        var userId =
            user?.Id
            ?? http.ReadRequest(ctx => ctx.TryGetUserId(out var id) ? id : Guid.Empty, Guid.Empty);
        var rows = ReadRows(simple.SelectMany(t => owners[t.Id].StreamRows).ToList());
        foreach (var title in simple)
        {
            var versions = owners[title.Id]
                .StreamRows.Select(id => rows.GetValueOrDefault(id))
                .OfType<Video>();
            if (decorator.Order.First(versions, title, userId) is { } row)
                found[title.Id] = [row.Id];
        }

        return found;
    }

    // What the order of the versions goes by, not the whole items.
    private Dictionary<Guid, Video> ReadRows(List<Guid> ids)
    {
        if (ids.Count == 0)
            return [];

        using var db = dbFactory.CreateDbContext();
        return db
            .BaseItems.AsNoTracking()
            .Where(i => ids.Contains(i.Id))
            .Select(i => new { i.Id, i.RunTimeTicks, i.ExternalId })
            .AsEnumerable()
            .ToDictionary(
                i => i.Id,
                i =>
                    (Video)
                        new Movie
                        {
                            Id = i.Id,
                            RunTimeTicks = i.RunTimeTicks,
                            ExternalId = i.ExternalId,
                        }
            );
    }

    // Without the images a file merged in may have: their address would name the title.
    private Dictionary<Guid, List<ChapterInfo>> Read(List<Guid> ids)
    {
        if (ids.Count == 0)
            return [];

        using var db = dbFactory.CreateDbContext();
        return db
            .Chapters.AsNoTracking()
            .Where(c => ids.Contains(c.ItemId))
            .OrderBy(c => c.StartPositionTicks)
            .Select(c => new { c.ItemId, c.StartPositionTicks, c.Name })
            .AsEnumerable()
            .GroupBy(c => c.ItemId)
            .ToDictionary(
                g => g.Key,
                g =>
                    g.Select(c => new ChapterInfo
                    {
                        StartPositionTicks = c.StartPositionTicks,
                        Name = c.Name,
                    })
                        .ToList()
            );
    }
}
