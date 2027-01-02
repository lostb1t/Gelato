using System.Reflection;
using Gelato.Decorators;
using Gelato.Filters;
using Gelato.Services;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Logging.Abstractions;

var id = Guid.NewGuid();
var title = new Movie { Id = id, Tags = [PrivateSearchTitles.Tag, PrivateSearchTitles.OwnerTag(Guid.NewGuid())] };
var library = Stub<ILibraryManager>.Create((method, args) => method.Name == "GetItemById" ? title : null);
var persistence = Stub<IItemPersistenceService>.Create((_, _) => null);
var pending = new PendingSearchTitles(persistence, new(() => library), null!, null!, null!);
var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
http.HttpContext.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new ControllerActionDescriptor { ActionName = "CreateCollection" }), "test"));
var inner = Stub<ICollectionManager>.Create((method, _) => method.Name == "CreateCollectionAsync" ? Task.FromResult(new BoxSet()) : null);
var decorator = new CollectionManagerDecorator(inner, null!, library, null!, null!, pending, new PrivateSearchTitles(persistence, new(() => library), null!), null!, http, NullLogger<CollectionManagerDecorator>.Instance);
await decorator.CreateCollectionAsync(new CollectionCreationOptions { ItemIdList = [id.ToString()] });
if (PrivateSearchTitles.IsPrivate(title)) throw new Exception("A successfully created public collection must release the private title");
Console.WriteLine("PASS: collection creation releases title");

var failedTitle = new Movie { Id = Guid.NewGuid(), Tags = [PrivateSearchTitles.Tag, PendingSearchTitles.Tag] };
var failedLibrary = Stub<ILibraryManager>.Create((method, args) => method.Name == "GetItemById" && (Guid)args![0]! == failedTitle.Id ? failedTitle : null);
var failedPending = new PendingSearchTitles(persistence, new(() => failedLibrary), null!, null!, null!);
var failedDecorator = new CollectionManagerDecorator(inner, null!, failedLibrary, null!, null!, failedPending, new PrivateSearchTitles(persistence, new(() => failedLibrary), null!), null!, http, NullLogger<CollectionManagerDecorator>.Instance);
http.HttpContext.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new ControllerActionDescriptor { ActionName = "AddToCollection" }), "test"));
try { await failedDecorator.AddToCollectionAsync(Guid.NewGuid(), [failedTitle.Id]); throw new Exception("Expected invalid collection failure"); }
catch (ArgumentException) { }
if (!PrivateSearchTitles.IsPrivate(failedTitle) || !PendingSearchTitles.IsPending(failedTitle)) throw new Exception("Failed add must preserve private and pending tags");
Console.WriteLine("PASS: failed add preserves privacy");

var scanTitle = new Movie { Id = Guid.NewGuid(), Tags = [PrivateSearchTitles.Tag, PendingSearchTitles.Tag] };
var scanLibrary = Stub<ILibraryManager>.Create((method, args) => method.Name == "GetItemById" && (Guid)args![0]! == scanTitle.Id ? scanTitle : null);
var scanPending = new PendingSearchTitles(persistence, new(() => scanLibrary), null!, null!, null!);
var scanDecorator = new CollectionManagerDecorator(inner, null!, scanLibrary, null!, null!, scanPending, new PrivateSearchTitles(persistence, new(() => scanLibrary), null!), null!, http, NullLogger<CollectionManagerDecorator>.Instance);
http.HttpContext.SetEndpoint(null);
await scanDecorator.CreateCollectionAsync(new CollectionCreationOptions { ItemIdList = [scanTitle.Id.ToString()] });
if (!PrivateSearchTitles.IsPrivate(scanTitle) || !PendingSearchTitles.IsPending(scanTitle)) throw new Exception("Background collection creation must preserve tags");
Console.WriteLine("PASS: background collection creation preserves tags");

http.HttpContext.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new ControllerActionDescriptor { ActionName = "CreateCollection" }), "test"));
var failingInner = Stub<ICollectionManager>.Create((method, _) => method.Name == "CreateCollectionAsync" ? Task.FromException<BoxSet>(new InvalidOperationException("creation failed")) : null);
var failingDecorator = new CollectionManagerDecorator(failingInner, null!, scanLibrary, null!, null!, scanPending, new PrivateSearchTitles(persistence, new(() => scanLibrary), null!), null!, http, NullLogger<CollectionManagerDecorator>.Instance);
try { await failingDecorator.CreateCollectionAsync(new CollectionCreationOptions { ItemIdList = [scanTitle.Id.ToString()] }); throw new Exception("Expected creation failure"); }
catch (InvalidOperationException) { }
if (!PrivateSearchTitles.IsPrivate(scanTitle) || !PendingSearchTitles.IsPending(scanTitle)) throw new Exception("Failed collection creation must preserve tags");
Console.WriteLine("PASS: failed creation preserves tags");

// Exercise the actual BaseItem refresh dispatch, including the first write after an await.
{
    var owner = PrivateSearchTitles.OwnerTag(Guid.NewGuid());
    var refreshTitle = new Movie { Id = Guid.NewGuid(), Name = "private", Tags = [PrivateSearchTitles.Tag, owner, PendingSearchTitles.Tag, "old"] };
    var stored = refreshTitle.Tags.ToArray();
    var refreshPersistence = new ItemPersistenceServiceDecorator(Stub<IItemPersistenceService>.Create((method, args) => {
        if (method.Name == "SaveItems") stored = ((IReadOnlyList<BaseItem>)args![0]!)[0].Tags.ToArray();
        return null;
    }), new ItemWriteCounter(), new Lazy<Gelato.GelatoManager>(() => throw new Exception("Unexpected manager")), NullLogger<ItemPersistenceServiceDecorator>.Instance);
    var refreshLibrary = Stub<ILibraryManager>.Create((method, args) => {
        if (method.Name == "RetrieveItem") return new Movie { Id = refreshTitle.Id, Tags = stored.ToArray() };
        if (method.Name == "GetItemById") return refreshTitle;
        if (method.Name == "GetItemList") return new List<BaseItem>();
        if (method.Name == "GetLocalAlternateVersionIds") return Array.Empty<Guid>();
        if (method.Name == "UpdateItemAsync") { refreshPersistence.SaveItems([(BaseItem)args![0]!], CancellationToken.None); return Task.CompletedTask; }
        return null;
    });
    BaseItem.LibraryManager = refreshLibrary;
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    async Task<ItemUpdateType> Refresh(BaseItem item) {
        await gate.Task;
        item.Tags = ["provider"];
        await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataDownload, CancellationToken.None);
        return ItemUpdateType.MetadataDownload;
    }
    BaseItem.ProviderManager = new ProviderManagerDecorator(Stub<IProviderManager>.Create((method, args) =>
        method.Name == "RefreshSingleItem" ? Refresh((BaseItem)args![0]!) : null), null!, new ItemEditLocks(), NullLogger<ProviderManagerDecorator>.Instance);
    var options = new MetadataRefreshOptions((IDirectoryService)null!) { ReplaceAllMetadata = true };
    var running = refreshTitle.RefreshMetadata(options, CancellationToken.None);
    if (running.IsCompleted) throw new Exception("Expected asynchronous refresh");
    gate.SetResult();
    await running;
    if (!stored.ToHashSet().SetEquals([PrivateSearchTitles.Tag, owner, PendingSearchTitles.Tag, "provider"])) throw new Exception("Refresh lost internal tags at save");
    Console.WriteLine("PASS: async refresh preserves internal marks on first write");

    // An explicit release while another refresh is awaiting providers must not be resurrected.
    gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    running = refreshTitle.RefreshMetadata(options, CancellationToken.None);
    new PrivateSearchTitles(refreshPersistence, new(() => refreshLibrary), null!).Release(refreshTitle);
    new PendingSearchTitles(refreshPersistence, new(() => refreshLibrary), null!, null!, null!).Release(refreshTitle);
    if (!stored.SequenceEqual(["provider"])) throw new Exception("Explicit release failed");
    gate.SetResult();
    await running;
    if (!stored.SequenceEqual(["provider"])) throw new Exception("Refresh resurrected released marks");
    Console.WriteLine("PASS: explicit release during async refresh remains effective");
}

// Deleted users can leave their owner tags behind. Release only titles with no live owner.
{
    var deletedOwner = Guid.NewGuid();
    var orphan = new Movie { Id = Guid.NewGuid(), Tags = [PrivateSearchTitles.Tag, PrivateSearchTitles.OwnerTag(deletedOwner), "genre"] };
    var orphanLibrary = Stub<ILibraryManager>.Create((method, args) =>
        method.Name == "GetItemById" && (Guid)args![0]! == orphan.Id ? orphan : null);
    var orphanPersistence = Stub<IItemPersistenceService>.Create((_, _) => null);
    var service = new PrivateSearchTitles(orphanPersistence, new(() => orphanLibrary), null!);
    service.ReleaseOrphans([orphan], []);
    if (PrivateSearchTitles.IsPrivate(orphan)) throw new Exception("An orphaned private title must be released");
    var ownerId = Guid.NewGuid();
    var owned = new Movie { Id = Guid.NewGuid(), Tags = [PrivateSearchTitles.Tag, PrivateSearchTitles.OwnerTag(ownerId)] };
    service.ReleaseOrphans([owned], [ownerId]);
    if (!PrivateSearchTitles.IsPrivate(owned)) throw new Exception("A title with an owner must stay private");
    Console.WriteLine("PASS: orphan release");
}

Console.WriteLine("ALL PASS");

public class Stub<T> : DispatchProxy where T : class
{
    public Func<MethodInfo, object?[]?, object?> Handler = null!;
    public static T Create(Func<MethodInfo, object?[]?, object?> handler) { var value = DispatchProxy.Create<T, Stub<T>>(); ((Stub<T>)(object)value).Handler = handler; return value; }
    protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args);
}
