using Jellyfin.Data.Enums;
using MediaBrowser.Model.MediaInfo;
using Jellyfin.Database.Implementations.Entities; // User
using Gelato.Services;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;

namespace Gelato.Decorators;

public sealed class DtoServiceDecorator(
    IDtoService inner,
    Lazy<GelatoManager> manager,
    IHttpContextAccessor http,
    ILibraryManager libraryManager,
    IUserDataManager userDataManager,
    ItemIdLookup idLookup,
    FirstVersionChapters chapters
) : IDtoService
{
    private readonly Lazy<GelatoManager> _manager = manager;
    private readonly IHttpContextAccessor _http = http;

    public double? GetPrimaryImageAspectRatio(BaseItem item) =>
        inner.GetPrimaryImageAspectRatio(item);

    public BaseItemDto GetBaseItemDto(
        BaseItem item,
        DtoOptions options,
        User? user = null,
        BaseItem? owner = null
    )
    {
        var counted = WithoutSourceCount(options);
        BaseItemDto dto;
        try
        {
            dto = inner.GetBaseItemDto(item, options, user, owner);
        }
        finally
        {
            options.Fields = counted ?? options.Fields;
        }

        AddPrimaryVersionFields(dto, item, options, user);
        if (counted is not null)
        {
            CountSources([dto], [item], user);
        }

        if (options.ContainsField(ItemFields.Chapters))
        {
            chapters.Fill([(dto, item)], user);
        }

        Patch(dto, item, _http.ReadRequest(ctx => ctx.IsApiListing(), false), user, CollectionFolders());
        return dto;
    }

    // Read when the first remote title asks for it, and once for a whole list.
    private Lazy<List<Folder>> CollectionFolders() => new(() => _manager.Value.GetCollectionFolders());

    /// <summary>
    /// A stream row is a version of its movie/episode, and clients show it as the page item when it
    /// is picked. Give it the movie's images, cast and tags: rows store no images or people, and
    /// their only tag marks them as stream rows. Image requests for a row are served from the movie
    /// by ImageResourceFilter. The watch state is the movie's too: StreamUserDataSync copies what is
    /// saved on a stream to the movie, and rows linked or added later hold none of it.
    /// </summary>
    private void AddPrimaryVersionFields(
        BaseItemDto dto,
        BaseItem item,
        DtoOptions options,
        User? user
    )
    {
        if (
            !item.IsStreamRow()
            || (item as Video)?.PrimaryVersionId is not { } primaryId
            || libraryManager.GetItemById(primaryId) is not { } primary
        )
        {
            return;
        }

        if (options.ContainsField(ItemFields.Tags))
        {
            dto.Tags = primary.Tags;
        }

        if (
            dto.UserData is { } userData
            && user is not null
            && userDataManager.GetUserDataDto(primary, user) is { } primaryData
        )
        {
            userData.Played = primaryData.Played;
            userData.PlayCount = primaryData.PlayCount;
            userData.PlaybackPositionTicks = primaryData.PlaybackPositionTicks;
            userData.PlayedPercentage = primaryData.PlayedPercentage;
            userData.LastPlayedDate = primaryData.LastPlayedDate;
            userData.IsFavorite = primaryData.IsFavorite;
            userData.Likes = primaryData.Likes;
            userData.Rating = primaryData.Rating;
        }

        var addPeople = dto.People is not { Length: > 0 } && options.ContainsField(ItemFields.People);
        if (!options.EnableImages && !addPeople)
        {
            return;
        }

        List<ItemFields> fields = [ItemFields.PrimaryImageAspectRatio];
        if (addPeople)
        {
            fields.Add(ItemFields.People);
        }

        var primaryDto = inner.GetBaseItemDto(
            primary,
            new DtoOptions(false)
            {
                Fields = fields,
                EnableImages = options.EnableImages,
                ImageTypes = options.ImageTypes,
                ImageTypeLimit = options.ImageTypeLimit,
                EnableUserData = false,
            },
            user
        );

        if (addPeople)
        {
            dto.People = primaryDto.People;
        }

        if (options.EnableImages)
        {
            dto.ImageTags = primaryDto.ImageTags;
            dto.BackdropImageTags = primaryDto.BackdropImageTags;
            dto.ImageBlurHashes = primaryDto.ImageBlurHashes;
            if (options.ContainsField(ItemFields.PrimaryImageAspectRatio))
            {
                dto.PrimaryImageAspectRatio = primaryDto.PrimaryImageAspectRatio;
            }
        }
    }

    /// <summary>
    /// Stream rows are linked as versions, so Jellyfin counts them into MediaSourceCount and
    /// clients badge every movie card with the number of streams. Count them as the one source
    /// they stand in for, like before they were versions.
    /// </summary>
    /// <remarks>
    /// Jellyfin is not asked for the count at all: it loads every version of a title and asks each
    /// for its own local versions, 2 N + 3 commands for N stream rows, per title on the page.
    /// One query says which titles have versions and whether any is not a stream row. Only those
    /// (and a version shown itself) get Jellyfin's count, less the rows.
    /// </remarks>
    private void CountSources(
        IReadOnlyList<BaseItemDto> dtos,
        IReadOnlyDictionary<Guid, BaseItem> items,
        User? user
    )
    {
        var videos = new List<(BaseItemDto Dto, Video Video)>();
        foreach (var dto in dtos)
        {
            if (items.TryGetValue(dto.Id, out var item) && item is Video video)
            {
                videos.Add((dto, video));
            }
        }

        if (videos.Count == 0)
        {
            return;
        }

        var owners = idLookup.VersionOwners(
            videos.Where(v => !v.Video.PrimaryVersionId.HasValue).Select(v => v.Video.Id).ToList()
        );
        foreach (var (dto, video) in videos)
        {
            // No versions, or stream rows alone: the one source they stand in for.
            if (
                !video.PrimaryVersionId.HasValue
                && (!owners.TryGetValue(video.Id, out var owner) || !owner.HasOtherVersions)
            )
            {
                continue;
            }

            dto.MediaSourceCount = inner
                .GetBaseItemDto(
                    video,
                    new DtoOptions(false)
                    {
                        Fields = [ItemFields.MediaSourceCount],
                        EnableImages = false,
                        EnableUserData = false,
                    },
                    user
                )
                .MediaSourceCount;
            CountStreamsAsOneSource(dto, video);
        }
    }

    private void CountSources(BaseItemDto[] dtos, BaseItem[] items, User? user) =>
        CountSources(dtos, items.ToDictionary(i => i.Id), user);

    /// <summary>
    /// Takes <see cref="ItemFields.MediaSourceCount"/> out of the options for Jellyfin's part.
    /// Returns the fields to put back, or null when the count was not asked for.
    /// </summary>
    private static IReadOnlyList<ItemFields>? WithoutSourceCount(DtoOptions options)
    {
        if (!options.ContainsField(ItemFields.MediaSourceCount))
        {
            return null;
        }

        var fields = options.Fields;
        options.Fields = fields.Where(f => f != ItemFields.MediaSourceCount).ToArray();
        return fields;
    }

    private void CountStreamsAsOneSource(BaseItemDto dto, Video video)
    {
        if (dto.MediaSourceCount is not > 1)
        {
            return;
        }

        // A version reports its movie's count, like Jellyfin does. The links are counted in the
        // database, as Jellyfin does: search results are built from new instances whose links are
        // empty. Versions merged in by hand still count.
        var owner = video.PrimaryVersionId is { } primaryId
            ? libraryManager.GetItemById(primaryId) as Video
            : video;
        var streams = owner is null
            ? 0
            : libraryManager.GetLinkedAlternateVersions(owner).Count(v => v.IsStreamRow());
        if (streams == 0)
            return;

        var count = dto.MediaSourceCount.Value - streams;
        dto.MediaSourceCount = count > 1 ? count : null;
    }

    public IReadOnlyList<BaseItemDto> GetBaseItemDtos(
        IReadOnlyList<BaseItem> items,
        DtoOptions options,
        User? user = null,
        BaseItem? owner = null,
        bool skipVisibilityCheck = false
    )
    {
        // A collection's user data is counted from its movies, which makes a list of collections
        // slow. Only in such a list: beside a collection in a mixed one (favourites, a search)
        // the movies keep their watched ticks and resume bars.
        var userData = options.EnableUserData;
        if (items.Count > 0 && items.All(i => i.GetBaseItemKind() == BaseItemKind.BoxSet))
        {
            options.EnableUserData = false;
        }

        var counted = WithoutSourceCount(options);
        IReadOnlyList<BaseItemDto> list;
        try
        {
            list = inner.GetBaseItemDtos(items, options, user, owner, skipVisibilityCheck);
        }
        finally
        {
            options.Fields = counted ?? options.Fields;
            options.EnableUserData = userData;
        }

        // By id: the inner service leaves out items the user may not see, so the DTOs do not line
        // up with the items by position.
        var byId = new Dictionary<Guid, BaseItem>();
        foreach (var candidate in items)
        {
            byId.TryAdd(candidate.Id, candidate);
        }
        var folders = CollectionFolders();
        foreach (var itemDto in list)
        {
            byId.TryGetValue(itemDto.Id, out var source);
            Patch(itemDto, source, true, user, folders);
            if (source is null)
                continue;

            AddPrimaryVersionFields(itemDto, source, options, user);
        }

        if (counted is not null)
        {
            CountSources(list, byId, user);
        }

        if (options.ContainsField(ItemFields.Chapters))
        {
            chapters.Fill(
                [.. list.Where(d => byId.ContainsKey(d.Id)).Select(d => (d, byId[d.Id]))],
                user
            );
        }

        return list;
    }

    public BaseItemDto GetItemByNameDto(
        BaseItem item,
        DtoOptions options,
        List<BaseItem>? taggedItems,
        User? user = null
    )
    {
        var dto = inner.GetItemByNameDto(item, options, taggedItems, user);
        Patch(dto, item, _http.ReadRequest(ctx => ctx.IsApiListing(), false), user, CollectionFolders());
        return dto;
    }

    private void Patch(
        BaseItemDto dto,
        BaseItem? item,
        bool isList,
        User? user,
        Lazy<List<Folder>> folders
    )
    {
        // Gelato's own mark for a title opened from search (PendingTagFilter keeps it in the item).
        if (
            dto.Tags is { Length: > 0 } tags
            && tags.Any(t => t == PendingSearchTitles.Tag || PrivateSearchTitles.IsMark(t))
        )
            dto.Tags =
            [
                .. tags.Where(t => t != PendingSearchTitles.Tag && !PrivateSearchTitles.IsMark(t)),
            ];

        if (
            item is not null
            && user is not null
            && dto.IsRemoteTitle()
            && item.IsAuthorizedToDelete(user, folders.Value)
        )
        {
            dto.CanDelete = true;
        }

        if (dto.IsRemoteTitle())
        {
            dto.CanDownload = true;
            // mark if placeholder
            if (
                isList
                // The item menu's read syncs nothing, so a title it finds without streams may
                // well have some: its Play, Download and Copy stream URL look them up.
                || _http.ReadRequest(ctx => ctx.IsItemMenuRead(), false)
                || dto.MediaSources?.Length != 1
                || dto.Path is null
                || !dto.MediaSources[0].Path.HasGelatoPrefix()
            )
            {
                StubStreamPaths(dto);
                return;
            }

            dto.LocationType = LocationType.Virtual;
            dto.Path = null;
            dto.CanDownload = false;
            StubStreamPaths(dto);
        }
    }

    /// <summary>
    /// Takes the stream paths out of the DTO. A stream row's own path and the paths of a movie's
    /// or an episode's media sources are addon URLs with the debrid API key in them, so any client
    /// asking for Fields=MediaSources, and anything that logs or caches that answer, would get the
    /// key; the host in them is often one only the server can reach, and a client that trusts
    /// SupportsDirectPlay from the DTO instead of from PlaybackInfo tries it and times out.
    /// Clients get a stub they can only play through Jellyfin. MediaSourceManagerDecorator keeps
    /// the real URL on Jellyfin's own playback path.
    /// </summary>
    private static void StubStreamPaths(BaseItemDto dto)
    {
        if (dto.Path is not null && dto.Path.IsUrl())
        {
            dto.Path = "/stub";
        }

        NameDownloadFile(dto);

        foreach (var source in dto.MediaSources ?? [])
        {
            source.Stub();
        }
    }

    /// <summary>
    /// Ends the path of a title that downloads in a file extension. Clients name the file they save
    /// after it, and Jellyfin's iOS app takes all of a path without a dot for the extension:
    /// "Name.gelato://stub/tt1" is in a folder that does not exist, so its download failed before
    /// it asked the server for anything.
    /// </summary>
    private static void NameDownloadFile(BaseItemDto dto)
    {
        if (
            dto.Path is null
            || dto.CanDownload != true
            || dto.Type is not (BaseItemKind.Movie or BaseItemKind.Episode)
        )
        {
            return;
        }

        // Listings carry no sources, and a stream not probed yet has no container.
        var containers = (dto.MediaSources?.FirstOrDefault()?.Container ?? dto.Container ?? "").Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        );
        var extension = containers.Contains("mp4") ? "mp4" : containers.FirstOrDefault() ?? "mkv";
        dto.Path = $"{dto.Path}.{extension}";
    }
}
