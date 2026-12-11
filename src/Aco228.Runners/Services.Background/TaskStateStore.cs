using Aco228.MongoDb.Models;
using Aco228.MongoDb.Services;
using Aco228.Runners.Core.Tasks;
using Aco228.Runners.Documents;
using Aco228.Runners.Models.Tasks;
using MongoDB.Driver;

namespace Aco228.Runners.Services.Background;

// All TaskStates writes are targeted updates: several machines write the same shared documents.
internal class TaskStateStore
{
    public static TimeSpan LockExpiry => TaskStateDocument.LockExpiry;
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(1);

    private readonly IMongoRepo<TaskStateDocument> _stateRepo;
    private readonly IMongoRepo<TaskDocument> _oldTaskRepo;
    private IMongoCollection<TaskStateDocument> Collection => _stateRepo.GetCollection();
    private static FilterDefinitionBuilder<TaskStateDocument> F => Builders<TaskStateDocument>.Filter;
    private static UpdateDefinitionBuilder<TaskStateDocument> U => Builders<TaskStateDocument>.Update;

    public TaskStateStore(IMongoRepo<TaskStateDocument> stateRepo, IMongoRepo<TaskDocument> oldTaskRepo)
    {
        _stateRepo = stateRepo;
        _oldTaskRepo = oldTaskRepo;
    }

    public async Task EnsureIndex()
    {
        var keys = Builders<TaskStateDocument>.IndexKeys.Ascending(x => x.Name).Ascending(x => x.Owner);
        await Collection.Indexes.CreateOneAsync(new CreateIndexModel<TaskStateDocument>(keys, new CreateIndexOptions { Unique = true }));
    }

    // Creates the missing documents with the last run dates of the old "Tasks" collection (seedOwner = machine whose
    // dates are copied), so a task already done for its period doesn't run again. Existing documents get the timings from code.
    public async Task<List<TaskStateDocument>> Ensure(List<TaskDefinition> definitions, string owner, string seedOwner, bool createMissing)
    {
        if (!definitions.Any())
            return new();

        var names = definitions.Select(x => x.Name).ToList();
        var existing = await Collection.Find(F.Eq(x => x.Owner, owner) & F.In(x => x.Name, names)).ToListAsync();
        var seeds = await LoadOldDates(seedOwner, names);

        foreach (var definition in definitions)
        {
            var instance = definition.CreateInstance();
            var exists = existing.Any(x => x.Name == definition.Name);
            if (!exists && !createMissing)
                continue;

            var update = U
                .Set(x => x.Mode, definition.RunMode)
                .Set(x => x.From, instance.From)
                .Set(x => x.To, instance.To)
                .Set(x => x.Delay, instance.Delay)
                .Set(x => x.DelaySuccess, instance.DelaySuccess)
                .Set(x => x.OnlyOnDays, instance.OnlyOnDays)
                .Set(x => x.MaximumExecutionMinutes, instance.MaximumExecutionAllowed.TotalMinutes);

            if (!exists)
            {
                seeds.TryGetValue(definition.Name, out var seed);
                update = update
                    .SetOnInsert(x => x.LastExecutionUtc, seed?.LastExecutionUtc)
                    .SetOnInsert(x => x.LastSuccessExecutionInUtc, seed?.LastSuccessExecutionInUtc)
                    .SetOnInsert(x => x.CreatedUtc, DT.GetUnix());
            }

            try
            {
                await Collection.UpdateOneAsync(
                    F.Eq(x => x.Name, definition.Name) & F.Eq(x => x.Owner, owner),
                    update,
                    new UpdateOptions { IsUpsert = !exists });
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                // another machine created it at the same moment
            }
        }

        return await Collection.Find(F.Eq(x => x.Owner, owner) & F.In(x => x.Name, names)).ToListAsync();
    }

    private async Task<Dictionary<string, TaskDocument>> LoadOldDates(string? owner, List<string> names)
    {
        if (string.IsNullOrEmpty(owner))
            return new();

        var old = await _oldTaskRepo.GetCollection()
            .Find(Builders<TaskDocument>.Filter.Eq(x => x.Owner, owner) & Builders<TaskDocument>.Filter.In(x => x.Name, names))
            .ToListAsync();

        return old.GroupBy(x => x.Name).ToDictionary(x => x.Key, x => x.OrderByDescending(d => d.LastExecutionUtc).First());
    }

    public Task<List<TaskStateDocument>> LoadShared()
        => Collection.Find(F.Eq(x => x.Owner, TaskStateDocument.SharedOwner)).ToListAsync();

    public Task ReleaseLeftoverLocks(string runningOn)
        => Collection.UpdateManyAsync(F.Eq(x => x.RunningOn, runningOn), ClearLock());

    // One machine at a time: the lock is taken only when free or when its holder stopped sending heartbeats.
    public Task<TaskStateDocument?> TryClaimShared(string name, string runId, string runningOn)
    {
        var now = DateTime.UtcNow;
        var filter = F.Eq(x => x.Name, name)
                     & F.Eq(x => x.Owner, TaskStateDocument.SharedOwner)
                     & (F.Eq(x => x.RunId, null) | F.Lt(x => x.HeartbeatUtc, now - LockExpiry));

        return Collection.FindOneAndUpdateAsync<TaskStateDocument?>(filter, SetLock(runId, runningOn, now),
            new FindOneAndUpdateOptions<TaskStateDocument, TaskStateDocument?> { ReturnDocument = ReturnDocument.After });
    }

    public Task MarkStarted(TaskStateDocument document, string runId, string runningOn)
        => Collection.UpdateOneAsync(DocumentFilter(document), SetLock(runId, runningOn, DateTime.UtcNow));

    public Task ReleaseLock(TaskStateDocument document, string runId)
        => Collection.UpdateOneAsync(DocumentFilter(document) & F.Eq(x => x.RunId, runId), ClearLock());

    public Task Heartbeat(TaskStateDocument document, string runId)
        => Collection.UpdateOneAsync(DocumentFilter(document) & F.Eq(x => x.RunId, runId), U.Set(x => x.HeartbeatUtc, DateTime.UtcNow));

    public async Task Finish(TaskStateDocument document, string runId, string runningOn, TaskRunResult result, long durationMs)
    {
        await Collection.UpdateOneAsync(DocumentFilter(document), U
            .Set(x => x.LastExecutionUtc, document.LastExecutionUtc)
            .Set(x => x.LastSuccessExecutionInUtc, document.LastSuccessExecutionInUtc)
            .Set(x => x.LastFinishedUtc, DateTime.UtcNow)
            .Set(x => x.LastFinishedOn, runningOn)
            .Set(x => x.LastResult, result)
            .Set(x => x.LastDurationMs, durationMs)
            .Set(x => x.UpdatedUtc, DT.GetUnix()));

        await ReleaseLock(document, runId);
    }

    public Task ResetDates(TaskStateDocument document)
        => Collection.UpdateOneAsync(DocumentFilter(document), U
            .Set(x => x.LastExecutionUtc, DateTime.MinValue)
            .Set(x => x.LastSuccessExecutionInUtc, DateTime.MinValue));

    private static FilterDefinition<TaskStateDocument> DocumentFilter(TaskStateDocument document)
        => F.Eq(x => x.Name, document.Name) & F.Eq(x => x.Owner, document.Owner);

    private static UpdateDefinition<TaskStateDocument> SetLock(string runId, string runningOn, DateTime now)
        => U.Set(x => x.RunId, runId)
            .Set(x => x.RunningOn, runningOn)
            .Set(x => x.RunStartedUtc, now)
            .Set(x => x.HeartbeatUtc, now);

    private static UpdateDefinition<TaskStateDocument> ClearLock()
        => U.Set(x => x.RunId, null)
            .Set(x => x.RunningOn, null)
            .Set(x => x.RunStartedUtc, null)
            .Set(x => x.HeartbeatUtc, null);
}
