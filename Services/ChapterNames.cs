using System.Text.RegularExpressions;
using Jellyfin.Database.Implementations;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;

namespace Gelato.Services;

/// <summary>
/// Real names for chapters a file only numbers ("Chapter 01"), from another version of the title
/// with the same chapters.
/// </summary>
/// <remarks>
/// For what a client is told and for the skip segments. The stored names stay the file's.
/// </remarks>
public sealed partial class ChapterNames(IDbContextFactory<JellyfinDbContext> dbFactory)
{
    /// <summary>How far apart the same chapter may start in two releases.</summary>
    private const long Apart = TimeSpan.TicksPerSecond;

    /// <summary>A version's chapters, with its title and the language its library is in.</summary>
    public sealed record Version(Guid TitleId, string? Language, IReadOnlyList<ChapterInfo> Chapters);

    /// <summary>
    /// Names the numbered chapters of the versions, where another version has as many that start at
    /// the same times. Two queries however many versions there are.
    /// </summary>
    public void Borrow(IReadOnlyList<Version> versions)
    {
        var numbered = versions
            .Where(v => v.Chapters.Count > 1)
            .Select(v => (Version: v, Numbers: Placeholders([.. v.Chapters.Select(c => c.Name)])))
            .Where(v => v.Numbers.Contains(true))
            .ToList();
        if (numbered.Count == 0)
            return;

        using var db = dbFactory.CreateDbContext();
        var titles = numbered.Select(v => (Guid?)v.Version.TitleId).Distinct().ToList();

        // One chapter of every version first: it leaves out most of those that do not fit.
        var fitting = db
            .BaseItems.AsNoTracking()
            .Where(i => titles.Contains(i.PrimaryVersionId))
            .Join(
                db.Chapters.Where(c => c.ChapterIndex == 1),
                i => i.Id,
                c => c.ItemId,
                (i, c) => new { i.Id, i.PrimaryVersionId, c.StartPositionTicks, c.Name }
            )
            .AsEnumerable()
            .Where(c =>
                numbered.Any(v =>
                    v.Version.TitleId == c.PrimaryVersionId
                    && Math.Abs(v.Version.Chapters[1].StartPositionTicks - c.StartPositionTicks)
                        <= Apart
                    && (!v.Numbers[1] || Unnumbered(v.Version.Chapters[1].Name) != Unnumbered(c.Name))
                )
            )
            .ToDictionary(c => c.Id, c => c.PrimaryVersionId!.Value);
        if (fitting.Count == 0)
            return;

        var ids = fitting.Keys.ToList();
        var named = db
            .Chapters.AsNoTracking()
            .Where(c => ids.Contains(c.ItemId))
            .Select(c => new { c.ItemId, c.StartPositionTicks, c.Name })
            .AsEnumerable()
            .GroupBy(c => c.ItemId)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var chapters = g.OrderBy(c => c.StartPositionTicks).ToList();
                string?[] names = [.. chapters.Select(c => c.Name)];
                return (
                    Title: fitting[g.Key],
                    Starts: chapters.ConvertAll(c => c.StartPositionTicks),
                    Names: names,
                    Numbers: Placeholders(names),
                    Language: LanguageOf(names)
                );
            })
            // Another one that mostly counts is no help.
            .Where(d => d.Numbers.Count(n => n) * 2 < d.Names.Length)
            .ToLookup(d => d.Title);

        foreach (var (version, numbers) in numbered)
        {
            var from = named[version.TitleId]
                .Where(d =>
                    d.Starts.Count == version.Chapters.Count
                    && d.Starts.Zip(version.Chapters)
                        .All(p => Math.Abs(p.First - p.Second.StartPositionTicks) <= Apart)
                )
                .OrderBy(d => Rank(d.Language, version.Language))
                .ThenBy(d => d.Numbers.Count(n => n))
                .FirstOrDefault();
            if (from.Names is null)
                continue;

            for (var i = 0; i < numbers.Length; i++)
            {
                if (numbers[i] && !from.Numbers[i])
                    version.Chapters[i].Name = from.Names[i];
            }
        }
    }

    /// <summary>
    /// Which names say nothing: those without a letter ("01", a time), and those that only count,
    /// when at least half of the version's are the same but for the number ("Chapter 1", "Глава 01").
    /// </summary>
    private static bool[] Placeholders(string?[] names)
    {
        var words = Array.ConvertAll(names, Unnumbered);
        var counted = names
            .Zip(words)
            .Where(n => n.First != n.Second)
            .GroupBy(n => n.Second)
            .Where(g => g.Count() > 1 && g.Count() * 2 >= names.Length)
            .Select(g => g.Key)
            .ToHashSet();
        return
        [
            .. names.Zip(
                words,
                (name, word) => !word.Any(char.IsLetter) || (name != word && counted.Contains(word))
            ),
        ];
    }

    private static string Unnumbered(string? name) => Digits().Replace(name ?? "", "");

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    // The library's language, then English (which names without any of the words below mostly are),
    // then any other.
    private static int Rank(string? language, string? wanted) =>
        language is not null
        && wanted is not null
        && wanted.StartsWith(language, StringComparison.OrdinalIgnoreCase)
            ? 0
        : language is null or "en" ? 1
        : 2;

    // Chapters carry no language: a guess from the small words, good enough to choose between two
    // versions whose names are both right.
    private static readonly (string Language, HashSet<string> Words)[] SmallWords =
    [
        ("en", ["the", "of", "and", "to", "a", "is", "for", "with", "you", "on"]),
        ("de", ["der", "die", "das", "und", "ein", "eine", "im", "ist", "zu", "von", "mit", "auf"]),
        ("fr", ["le", "la", "les", "du", "des", "et", "un", "une", "est", "au", "de"]),
        ("es", ["el", "la", "los", "las", "del", "y", "un", "una", "en", "de"]),
        ("it", ["il", "la", "gli", "di", "del", "della", "e", "un", "una", "che"]),
        ("pt", ["o", "a", "os", "as", "do", "da", "e", "um", "uma", "de"]),
        ("nl", ["de", "het", "een", "en", "van", "op", "is", "met"]),
    ];

    private static string? LanguageOf(string?[] names)
    {
        var text = string.Join(' ', names).ToLowerInvariant();
        // Another alphabet: which language does not matter, only that it is neither of the first two
        // ranks, unless it is Russian and asked for.
        var letters = text.Count(char.IsLetter);
        if (text.Count(c => c is >= '\u0400' and <= '\u04FF') * 2 > letters)
            return "ru";
        if (text.Count(c => char.IsLetter(c) && c > '\u024F') * 2 > letters)
            return "other";

        var words = Word().Matches(text).Select(m => m.Value).ToList();
        var (language, hits) = SmallWords
            .Select(l => (l.Language, Hits: words.Count(l.Words.Contains)))
            .MaxBy(l => l.Hits);
        return hits == 0 ? null : language;
    }

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Word();
}
