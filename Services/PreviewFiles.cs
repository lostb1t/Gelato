using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gelato.Services;

/// <summary>
/// Where the scrubbing previews of streams are kept: a folder per movie or episode, in it one per
/// file its streams play.
/// </summary>
/// <remarks>
/// In the data folder, as Jellyfin's own trickplay images: its cache cleanup would take them after
/// 30 days. They stay until the addon no longer lists the file, seen when the title's streams are
/// synced, or until the title is deleted. A purge of the streams alone keeps them: the next visit
/// brings back the same ones.
/// </remarks>
public sealed class PreviewFiles(
    IApplicationPaths paths,
    Lazy<ILibraryManager> library,
    ILogger<PreviewFiles> log
) : IHostedService
{
    private string Root => Path.Combine(paths.DataPath, "gelato", "trickplay");

    public Task StartAsync(CancellationToken cancellationToken)
    {
        library.Value.ItemRemoved += OnRemoved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        library.Value.ItemRemoved -= OnRemoved;
        return Task.CompletedTask;
    }

    // A stream row has no folder under its own id: only its title's deletion finds one.
    private void OnRemoved(object? sender, ItemChangeEventArgs e) => Delete(FolderOf(e.Item.Id));

    /// <summary>The folder of a stream's previews.</summary>
    public string FolderOf(Video row) =>
        Path.Combine(FolderOf(row.PrimaryVersionId ?? row.Id), KeyOf(row));

    /// <summary>Whether any stream of the movie or episode has previews.</summary>
    public bool HasAny(Guid title) => Directory.Exists(FolderOf(title));

    /// <summary>A stream's preview, when it was made.</summary>
    public string? PictureOf(Video row, int index)
    {
        var file = PathOf(FolderOf(row), index);
        return File.Exists(file) ? file : null;
    }

    internal static string PathOf(string folder, int index) =>
        Path.Combine(folder, index.ToString(CultureInfo.InvariantCulture) + ".jpg");

    /// <summary>
    /// Deletes the previews of files none of the title's streams plays any more.
    /// </summary>
    public void Keep(Guid title, IEnumerable<Video> rows)
    {
        var folder = FolderOf(title);
        if (!Directory.Exists(folder))
            return;
        var keys = rows.Select(KeyOf).ToHashSet(StringComparer.Ordinal);
        foreach (var old in Directory.GetDirectories(folder))
        {
            if (!keys.Contains(Path.GetFileName(old)))
                Delete(old);
        }
    }

    /// <summary>
    /// Names the file a stream plays; null when the addon does not say which one it is, only its link.
    /// </summary>
    public static string? FileOf(Video row) =>
        row.GelatoData<string>("filename") is { Length: > 0 } && row.GelatoData<long?>("videoSize") is > 0
            ? KeyOf(row)
            : null;

    private string FolderOf(Guid title) =>
        Path.Combine(Root, title.ToString("N", CultureInfo.InvariantCulture));

    /// <summary>
    /// The file a stream plays rather than its link: the addon hands out new links to the same
    /// file, and its previews stay right.
    /// </summary>
    internal static string KeyOf(Video row)
    {
        var file =
            row.GelatoData<string>("filename") is { Length: > 0 } name
            && row.GelatoData<long?>("videoSize") is > 0 and { } size
                ? $"{name}|{size}"
                : row.GelatoData<Guid?>("guid")?.ToString("N") ?? row.Id.ToString("N");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(file)))[..32];
    }

    private void Delete(string folder)
    {
        if (!Directory.Exists(folder))
            return;
        try
        {
            Directory.Delete(folder, true);
            log.LogDebug("Previews: deleted {Folder}", Path.GetRelativePath(Root, folder));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "Previews: could not delete {Folder}", folder);
        }
    }
}
