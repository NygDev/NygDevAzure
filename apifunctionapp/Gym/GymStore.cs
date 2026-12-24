using System.Net;
using System.Text.Json;
using Microsoft.Azure.Cosmos;

namespace ApiFunctionApp.Gym;

/// <summary>
/// Everything the gym logger does to db/gym.
///
/// One container, partitioned on /objectId, so every read and every write here
/// is single-partition — nothing in this app fans out, and a user's documents
/// can be written in one <see cref="TransactionalBatch"/>, which is scoped to a
/// single logical partition. The 20 GB partition ceiling is not a constraint
/// worth thinking about: a session document is around 2 KB, so two hundred
/// sessions a year is 400 KB a year.
///
/// The workload is one write path firing far more often than everything else
/// put together — a set-tap, thirty or forty times a session — and reads that
/// are all scoped to one person's current block. So the shape of this class is
/// decided by the set-tap: it is a single patch, with no read in front of it
/// and no read-modify-write anywhere near it.
///
/// The object id every method takes is the caller's, off the validated
/// principal, and is never accepted from a request. See
/// <see cref="GymPrincipal"/> — it is the whole tenancy boundary.
/// </summary>
public sealed class GymStore(Container container)
{
    /// <summary>
    /// Every session in one block, newest first, with the entries needed to add
    /// them up.
    ///
    /// Both filters are on indexed paths — /type and /mesoId, two of the three
    /// in the container's policy — so this seeks rather than scans, and the
    /// sort is served by the range index on /id. That is what the ISO date key
    /// buys: newest-first is a single-property ORDER BY, so no composite index
    /// has to be declared for it.
    ///
    /// <c>c.entries</c> in the projection is the one expensive thing here, and
    /// it is deliberate. Volume and average RPE are derived rather than stored,
    /// and deriving them means pulling the sets — a block is at most 48
    /// documents of about 2 KB in one partition, so it is tens of RU rather
    /// than one. The day that stops being acceptable is the day a stored
    /// <c>totals</c> field is worth its backfill; until then this is the honest
    /// cost of not keeping a second copy of a derivable number.
    ///
    /// EnableScanInQuery is deliberately not set, as on the running dashboard's
    /// reads: a filter on a path the policy does not cover should be refused
    /// outright rather than quietly scan the partition on every call.
    /// </summary>
    private const string SessionsQuery = """
        SELECT c.id, c.week, c.dayIndex, c.status, c.entries
        FROM c
        WHERE c.type = @type AND c.mesoId = @mesoId
        ORDER BY c.id DESC
        """;

    /// <summary>
    /// Every session logged between two dates, newest first, whichever block it
    /// was in or none — History for someone who does not train in blocks.
    ///
    /// A range on <c>c.id</c> rather than a filter on the absence of
    /// <c>mesoId</c>, and the id is what makes that cheap: it is
    /// <c>session_</c> and an ISO date, so a date range is a range on the
    /// system index on id, beside the equality on /type the policy already
    /// covers. Nothing new has to be indexed. <c>NOT IS_DEFINED(c.mesoId)</c>
    /// would have answered only half the question anyway: a lifter who used to
    /// run blocks and stopped wants one history, not two.
    ///
    /// The upper bound is exclusive and is the day <em>after</em> the range,
    /// because a second session on the last day is <c>session_…_2</c>, which
    /// sorts after the bare date and before the next one.
    /// </summary>
    private const string SessionsBetweenQuery = """
        SELECT c.id, c.mesoId, c.week, c.dayIndex, c.status, c.entries
        FROM c
        WHERE c.type = @type AND c.id >= @from AND c.id < @until
        ORDER BY c.id DESC
        """;

    /// <summary>
    /// Every block this user has planned, newest first, with how many sessions
    /// each holds.
    ///
    /// The sort is on <c>c.id</c> and that is not incidental: a mesocycle id is
    /// a ULID behind a constant prefix, so lexical order is creation order, and
    /// newest-first costs the range index the system already keeps on id. It is
    /// the same trick the session query plays with ISO dates, and the same
    /// reason the data model leaves <c>createdAt</c> off the document.
    ///
    /// The counters are only projected, never filtered or sorted on, so they
    /// need nothing from the indexing policy — which is opt-in, and leaves them
    /// out.
    /// </summary>
    private const string MesocyclesQuery = """
        SELECT c.id, c.name, c.weeks, c.days, c.sessionCount, c.submittedCount, c.countsVerified
        FROM c
        WHERE c.type = @type
        ORDER BY c.id DESC
        """;

    /// <summary>
    /// Which block every session belongs to, and whether it is finished.
    ///
    /// <b>No longer run.</b> The block list reads counters stored on each
    /// mesocycle instead — see <see cref="MesocycleCounts"/> — because this
    /// query, small as its projection is, still loads every session the user
    /// has ever logged, and GROUP BY is not answered from the index. It stays
    /// only until the counters are verified in production; then this constant
    /// and this comment go.
    ///
    /// Two small fields per session and deliberately not a third: the block
    /// list needs counts, and <c>c.entries</c> — the sets, the bulk of the
    /// document — is what makes reading a block expensive. Projecting it here
    /// would make opening the Plan tab cost more than opening a whole block's
    /// History.
    ///
    /// Unfiltered by mesoId on purpose. One query counts every block at once,
    /// where a per-block query would be one round trip per row on a screen that
    /// exists to show all of them.
    ///
    /// Grouped server-side, so what comes back is at most two rows per block
    /// rather than one per session: a user's session count only grows, and
    /// without the GROUP BY the Plan tab would page through every workout ever
    /// logged to count them.
    /// </summary>
    private const string SessionOwnersQuery = """
        SELECT c.mesoId, c.status, COUNT(1) AS sessions
        FROM c
        WHERE c.type = @type
        GROUP BY c.mesoId, c.status
        """;

    /// <summary>
    /// How many of one block's sessions are in each status — what the stored
    /// counters on a block written before they existed are set from, once.
    ///
    /// Bounded where <see cref="SessionOwnersQuery"/> was not: filtered on
    /// <c>mesoId</c>, so it reads one block's sessions — 480 at the outside —
    /// and comes back as two rows at most.
    /// </summary>
    private const string BlockSessionCountsQuery = """
        SELECT c.status, COUNT(1) AS sessions
        FROM c
        WHERE c.type = @type AND c.mesoId = @mesoId
        GROUP BY c.status
        """;

    /// <summary>
    /// The newest block other than one, for repointing the user after a
    /// delete. TOP 1 on the same id-ordered index the block list uses, so it
    /// costs one small read rather than the whole list plus a session scan.
    /// </summary>
    private const string NewestOtherMesocycleQuery = """
        SELECT TOP 1 c.id
        FROM c
        WHERE c.type = @type AND c.id != @exceptId
        ORDER BY c.id DESC
        """;

    /// <summary>
    /// Every day template this user has saved, newest first.
    ///
    /// The same shape and the same reasoning as the block list: a template id is
    /// a ULID behind a constant prefix, so lexical order is creation order and
    /// newest-first costs the range index Cosmos already keeps on <c>id</c>.
    /// <c>c.plan</c> is projected because it is the whole document — a template
    /// is a name and twenty exercises at the outside, so there is no expensive
    /// half to leave behind the way a session's sets are.
    /// </summary>
    private const string TemplatesQuery = """
        SELECT c.id, c.name, c.plan
        FROM c
        WHERE c.type = @type
        ORDER BY c.id DESC
        """;

    /// <summary>
    /// How many documents of one type this user has, for the caps in front of
    /// saving a template or describing an exercise — see <see cref="CountAsync"/>.
    ///
    /// Counted server-side rather than by listing and measuring: the answer is
    /// one number on a page of one, where the list is every document in full.
    /// Saving is rare enough that a query in front of the write costs nothing
    /// anyone notices.
    /// </summary>
    private const string CountOfTypeQuery = """
        SELECT VALUE COUNT(1)
        FROM c
        WHERE c.type = @type
        """;

    /// <summary>
    /// Every custom exercise this user has described.
    ///
    /// Unordered on purpose. The id is a hash of the name, so ordering by it
    /// would be ordering by nothing, and ordering by <c>c.name</c> would need
    /// an index this container does not keep for a list of at most
    /// <see cref="GymLimits.MaxExercisesPerUser"/> — sorted in memory instead.
    ///
    /// <c>c["group"]</c> rather than <c>c.group</c>: GROUP is a reserved word
    /// in Cosmos SQL, and the dotted form is a syntax error — a 400 on every
    /// list, which the endpoint reports as an indexing problem because that is
    /// what a 400 on a query usually is. Bracket notation reaches the property
    /// regardless, and the projected field is still named <c>group</c>.
    ///
    /// Every field <see cref="SerializeExercise"/> writes has to be named here.
    /// One left out reads as "not described" rather than failing, and the
    /// screen that edits an exercise sends back the whole record it was given
    /// — so a field missing from this list is a field the next save deletes.
    /// </summary>
    private const string ExercisesQuery = """
        SELECT c.id, c.name, c.equipment, c["group"], c.muscles, c.variationOf,
               c.pattern, c.needs, c.load, c.perSide, c.alternatives, c.cues
        FROM c
        WHERE c.type = @type
        """;

    /// <summary>
    /// The ids of one block's sessions, for the cascade behind a block delete.
    ///
    /// Ids and status alone: this feeds a list of delete operations, and the
    /// status is what says which of the block's counters each delete takes
    /// one off. Anything else on the document would be read and thrown away.
    /// </summary>
    private const string SessionIdsQuery = """
        SELECT c.id, c.status
        FROM c
        WHERE c.type = @type AND c.mesoId = @mesoId
        """;

    /// <summary>
    /// How many operations go in one transactional batch.
    ///
    /// Cosmos caps a batch at 100, and the cascade below can exceed that — a
    /// block is 48 cells but a cell holds up to ten sessions, so the ceiling is
    /// 480 documents rather than 48.
    /// </summary>
    private const int MaxBatchOperations = 100;

    /// <summary>
    /// How many times a block written before the counters existed is counted
    /// before the list gives up on storing the answer for now.
    ///
    /// Each retry is a session write landing between the count and the store —
    /// someone logging in that block at that moment — so three in a row is a
    /// workout in progress rather than bad luck, and the next list can try
    /// again.
    /// </summary>
    private const int MaxCountAttempts = 3;

    /// <summary>
    /// How many passes a block delete makes before giving up on a block that
    /// keeps changing under it.
    ///
    /// The same reasoning as the count above: each pass that has to start
    /// again is a session written in that block while it was being deleted,
    /// so three in a row is somebody training in it, not bad luck.
    /// </summary>
    private const int MaxDeleteAttempts = 3;

    /// <summary>
    /// How many sessions one calendar date may hold before the API stops
    /// suffixing and says so.
    ///
    /// A genuine two-a-day is real and gets <c>_2</c>. Ten is not a training
    /// day; it is a client that has lost track of the id it was given, and
    /// answering rather than minting an eleventh document is what keeps that
    /// from filling a partition quietly.
    /// </summary>
    private const int MaxSessionsPerDate = 10;

    /// <summary>
    /// The response body is never read on a write. The client is already
    /// configured this way in Program.cs; saying it again here keeps these
    /// writes from depending on that. It saves bandwidth and latency, not RU.
    /// </summary>
    private static readonly ItemRequestOptions WriteOptions = new()
    {
        EnableContentResponseOnWrite = false,
    };

    // -----------------------------------------------------------------------
    // The pointer document
    // -----------------------------------------------------------------------

    /// <summary>
    /// Which block the user is in, in one point read.
    ///
    /// It is the first thing every screen needs, which is the whole reason the
    /// user document exists — <c>user_{objectId}</c> is constructible from the
    /// principal alone, so this costs one RU and no lookup in front of it.
    /// Null means a first run: nobody has planned a block yet.
    /// </summary>
    public async Task<string?> ReadCurrentMesoIdAsync(string objectId, CancellationToken cancellationToken)
    {
        var pointer = await PointReadAsync(
            objectId,
            GymIds.User(objectId),
            user => user.TryGetProperty("currentMesoId", out var current)
                && current.ValueKind == JsonValueKind.String
                    ? current.GetString()
                    : null,
            cancellationToken);

        return pointer?.Value;
    }

    // -----------------------------------------------------------------------
    // Mesocycles
    // -----------------------------------------------------------------------

    public async Task<Mesocycle?> ReadMesocycleAsync(
        string objectId,
        string mesoId,
        CancellationToken cancellationToken) =>
        (await PointReadAsync(objectId, GymIds.Mesocycle(mesoId), Mesocycle.Read, cancellationToken))?.Value;

    /// <summary>
    /// Writes a new block and points the user at it, in one transaction.
    ///
    /// Both documents are in the same logical partition — the user's — which is
    /// what makes a transactional batch legal here. It matters: the pointer and
    /// the thing it points at going in separately is how a user ends up
    /// current on a block that does not exist, or with a block nothing can
    /// reach. Cosmos applies both or neither.
    ///
    /// <paramref name="mesoId"/> is the id the client chose, and it is what
    /// makes a create safe to resend: the block is created rather than
    /// upserted, so a second attempt under the same id is a 409 that writes
    /// neither document, and the answer is the block the first attempt stored.
    /// The pointer is left alone in that case — the first attempt set it, and
    /// the user may have switched since. Null mints an id here, and then a
    /// resend is a second block.
    /// </summary>
    public async Task<Mesocycle> CreateMesocycleAsync(
        string objectId,
        string name,
        int weeks,
        IReadOnlyList<MesoDay> days,
        CancellationToken cancellationToken,
        string? mesoId = null)
    {
        mesoId ??= GymIds.NewMesocycleId();

        for (var attempt = 0; ; attempt++)
        {
            using var meso = SerializeMesocycle(objectId, mesoId, name, weeks, days);
            using var user = SerializeUser(objectId, mesoId);

            var batch = container.CreateTransactionalBatch(new PartitionKey(objectId));
            batch.CreateItemStream(meso);
            batch.UpsertItemStream(user);

            using var response = await batch.ExecuteAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return new Mesocycle(mesoId, name, weeks, days);
            }

            if (OperationStatus(response, 0) == HttpStatusCode.Conflict)
            {
                if (await ReadMesocycleAsync(objectId, mesoId, cancellationToken) is { } stored)
                {
                    return stored;
                }

                // Conflicted a moment ago and gone now: deleted in between.
                // Worth one more try at the same id, as Start does.
                if (attempt == 0)
                {
                    continue;
                }
            }

            throw Failure(response, $"Storing the mesocycle '{name}' and pointing the user at it failed.");
        }
    }

    /// <summary>
    /// Edits the plan in place: any of the name, the number of weeks, and the
    /// day labels.
    ///
    /// Nothing here can orphan a workout. Sessions are keyed on the date they
    /// were logged rather than on their position in the block, so shrinking a
    /// block hides cells rather than invalidating documents — which is the
    /// design's rule, and it is nearly free rather than something this has to
    /// enforce.
    ///
    /// Null means there is no such mesocycle in this user's partition.
    /// Otherwise the block as it now stands — Cosmos echoes the patched
    /// document back when asked, so the endpoint's answer costs no second
    /// read.
    /// </summary>
    public async Task<Mesocycle?> PatchMesocycleAsync(
        string objectId,
        string mesoId,
        string? name,
        int? weeks,
        IReadOnlyList<MesoDay>? days,
        CancellationToken cancellationToken)
    {
        var operations = new List<PatchOperation>(3);

        if (name is not null)
        {
            operations.Add(PatchOperation.Set("/name", name));
        }

        if (weeks is { } count)
        {
            operations.Add(PatchOperation.Set("/weeks", count));
        }

        if (days is not null)
        {
            operations.Add(PatchOperation.Set("/days", DayValues(days)));
        }

        if (operations.Count == 0)
        {
            // Nothing to change is not a failure, and it is also not worth a
            // write. The caller has already been told which fields it may send.
            return await ReadMesocycleAsync(objectId, mesoId, cancellationToken);
        }

        using var response = await container.PatchItemStreamAsync(
            GymIds.Mesocycle(mesoId),
            new PartitionKey(objectId),
            operations,
            new PatchItemRequestOptions { EnableContentResponseOnWrite = true },
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw Failure(response, $"Editing mesocycle {mesoId} failed.");
        }

        using var document = await JsonDocument.ParseAsync(response.Content, cancellationToken: cancellationToken);

        return Mesocycle.Read(document.RootElement);
    }

    /// <summary>
    /// Writes what a day was first trained as onto the day itself — but only
    /// while it plans nothing.
    ///
    /// A block can be created without planning a single exercise: the Plan tab
    /// asks for a name, a length and some day labels, and a day with an empty
    /// plan is ordinary rather than unfinished. What that costs is every later
    /// week of the same day — the logging screen has no target set count to
    /// show, the session opens empty, and the exercises have to be picked
    /// again from scratch. So the first workout logged against an unplanned day
    /// becomes its plan, and every following week is seeded from it.
    ///
    /// The filter predicate is the whole guard, and it is why this needs no
    /// read of its own to be safe: it applies only while the day still plans
    /// nothing, so a plan typed in the Plan tab while a session was open is
    /// never overwritten by the session finishing. A block written before
    /// planning existed has no <c>plan</c> property at all rather than an empty
    /// one, which is why the predicate tests both.
    ///
    /// False means the day was already planned — by hand or by an earlier
    /// session — or the block is gone. Neither is a failure of the submit this
    /// hangs off, which is why it is a bool rather than an exception.
    /// </summary>
    public async Task<bool> CaptureDayPlanAsync(
        string objectId,
        string mesoId,
        int dayIndex,
        IReadOnlyList<PlannedExercise> plan,
        CancellationToken cancellationToken)
    {
        var options = new PatchItemRequestOptions
        {
            FilterPredicate =
                $"FROM c WHERE (NOT IS_DEFINED(c.days[{dayIndex}].plan)) "
                + $"OR ARRAY_LENGTH(c.days[{dayIndex}].plan) = 0",
            EnableContentResponseOnWrite = false,
        };

        using var response = await container.PatchItemStreamAsync(
            GymIds.Mesocycle(mesoId),
            new PartitionKey(objectId),
            [PatchOperation.Set($"/days/{dayIndex}/plan", PlanValue(plan))],
            options,
            cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            return true;
        }

        if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            return false;
        }

        throw Failure(response, $"Planning day {dayIndex} of mesocycle {mesoId} from a session failed.");
    }

    /// <summary>
    /// Every block this user has planned, with what is in each.
    ///
    /// Two reads for the whole screen: the pointer, and one query for the
    /// blocks that carries each block's counters with it. What it no longer
    /// does is count — that was a second query over every session the user had
    /// ever logged, and its cost grew with every workout.
    ///
    /// The two are issued together rather than one after another. Neither
    /// reads what the other writes — the pointer is a point read, and the query
    /// fills a list of its own — so the sequential form bought two round trips
    /// for a screen that needs one. The CosmosClient is a singleton built to be
    /// shared, and every call here is single-partition.
    ///
    /// A block written before the counters existed is counted here, once, and
    /// the answer stored on it — see <see cref="VerifyCountsAsync"/>. That is a
    /// one-off cost per old block; every list after it is the two reads.
    ///
    /// A user with no blocks gets an empty list rather than a failure. That is
    /// the same first run <c>ReadCurrentMesoIdAsync</c> answers null for.
    /// </summary>
    public async Task<IReadOnlyList<MesocycleSummary>> ListMesocyclesAsync(
        string objectId,
        CancellationToken cancellationToken)
    {
        var blocks = new List<(Mesocycle Block, MesocycleCounts Counts)>();

        var pointer = ReadCurrentMesoIdAsync(objectId, cancellationToken);

        var listing = RunQueryAsync(
            objectId,
            new QueryDefinition(MesocyclesQuery).WithParameter("@type", GymIds.MesocycleType),
            "Reading this user's mesocycles failed.",
            document => blocks.Add((Mesocycle.Read(document), MesocycleCounts.Read(document))),
            cancellationToken);

        // WhenAll rather than two awaits, so that a failure in one does not
        // leave the other's exception unobserved. The pointer goes last
        // because WhenAll rethrows the first fault in argument order, and the
        // query's message names the read that broke where the pointer's is the
        // same for every screen that reads it.
        await Task.WhenAll(listing, pointer);

        var currentMesoId = await pointer;

        // Concurrently, for the same reason as above. It is a list of one or
        // two on the first open after the counters shipped, and empty on every
        // open after that.
        var verifying = blocks
            .Where(entry => !entry.Counts.Verified)
            .Select(entry => VerifyCountsAsync(objectId, entry.Block.Id, cancellationToken))
            .ToArray();

        var verified = (await Task.WhenAll(verifying))
            .Where(result => result is not null)
            .ToDictionary(result => result!.Value.MesoId, result => result!.Value.Counts, StringComparer.Ordinal);

        return blocks
            .Where(entry => entry.Counts.Verified || verified.ContainsKey(entry.Block.Id))
            .Select(entry =>
            {
                var counts = entry.Counts.Verified ? entry.Counts : verified[entry.Block.Id];

                return new MesocycleSummary(
                    entry.Block,
                    entry.Block.Id == currentMesoId,
                    counts.Sessions,
                    counts.Submitted);
            })
            .ToArray();
    }

    /// <summary>
    /// Counts one block written before the counters existed, and stores the
    /// answer on it.
    ///
    /// Such a block is not at zero. Every session written to it since the
    /// counters shipped has incremented them, so they hold a partial count —
    /// which is why <c>countsVerified</c> exists and why nothing trusts them
    /// until it is true. This overwrites the partial numbers with absolute
    /// ones.
    ///
    /// The ETag is what keeps that from racing a workout. Every session write
    /// that moves a counter writes the block in the same batch, so the block's
    /// ETag changes whenever the count could have; storing under the ETag read
    /// <em>before</em> counting means a session written mid-count fails the
    /// store with a 412 rather than being overwritten by a count that missed
    /// it. A 412 is answered by counting again.
    ///
    /// Null means the block is gone — deleted between the list and here — and
    /// it is dropped from the answer. If the count keeps losing the race, the
    /// latest count is the answer for this list and nothing is stored, so the
    /// next list tries again.
    /// </summary>
    private async Task<(string MesoId, MesocycleCounts Counts)?> VerifyCountsAsync(
        string objectId,
        string mesoId,
        CancellationToken cancellationToken)
    {
        MesocycleCounts counted = default;

        for (var attempt = 0; attempt < MaxCountAttempts; attempt++)
        {
            if (await PointReadAsync(objectId, GymIds.Mesocycle(mesoId), MesocycleCounts.Read, cancellationToken)
                is not (var current, var etag))
            {
                return null;
            }

            if (current.Verified)
            {
                // Another list got here first, or this is a retry after a 412
                // that was that list's store.
                return (mesoId, current);
            }

            var sessions = 0;
            var submitted = 0;

            await RunQueryAsync(
                objectId,
                new QueryDefinition(BlockSessionCountsQuery)
                    .WithParameter("@type", GymIds.SessionType)
                    .WithParameter("@mesoId", mesoId),
                $"Counting the sessions of mesocycle {mesoId} failed.",
                document =>
                {
                    var count = GymDocument.Int32(document, "sessions");

                    sessions += count;

                    if (GymDocument.String(document, "status") == GymSession.Submitted)
                    {
                        submitted += count;
                    }
                },
                cancellationToken);

            counted = new MesocycleCounts(sessions, submitted, Verified: true);

            using var response = await container.PatchItemStreamAsync(
                GymIds.Mesocycle(mesoId),
                new PartitionKey(objectId),
                [
                    PatchOperation.Set("/sessionCount", sessions),
                    PatchOperation.Set("/submittedCount", submitted),
                    PatchOperation.Set("/countsVerified", true),
                ],
                new PatchItemRequestOptions { IfMatchEtag = etag, EnableContentResponseOnWrite = false },
                cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return (mesoId, counted);
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode != HttpStatusCode.PreconditionFailed)
            {
                throw Failure(response, $"Storing the session counts of mesocycle {mesoId} failed.");
            }
        }

        return (mesoId, counted with { Verified = false });
    }

    /// <summary>
    /// Points the user at an existing block.
    ///
    /// The read in front of the write is the whole point of this method rather
    /// than a bare upsert: a pointer naming a block that is not there is the
    /// one state <c>GET /gym/mesocycles/current</c> cannot answer, and it
    /// reports it as <c>dangling_mesocycle</c> — a 500 — because nothing in
    /// this API is supposed to be able to produce it. Checking here is what
    /// keeps that true.
    ///
    /// Null means there is no such block in this user's partition. Otherwise
    /// the block just switched to — the read that guarded the write is the one
    /// the endpoint answers with, so it is not read a second time.
    /// </summary>
    public async Task<Mesocycle?> SwitchCurrentMesocycleAsync(
        string objectId,
        string mesoId,
        CancellationToken cancellationToken)
    {
        var mesocycle = await ReadMesocycleAsync(objectId, mesoId, cancellationToken);

        if (mesocycle is null)
        {
            return null;
        }

        using var user = SerializeUser(objectId, mesoId);

        using var response = await container.UpsertItemStreamAsync(
            user,
            new PartitionKey(objectId),
            WriteOptions,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw Failure(response, $"Pointing this user at mesocycle {mesoId} failed.");
        }

        return mesocycle;
    }

    /// <summary>
    /// Deletes a block and every session logged in it.
    ///
    /// A cascade rather than a refusal, and that is a choice with a cost: there
    /// is no undo and no soft delete anywhere in this API, so this is the one
    /// call that can destroy training history. It exists because the
    /// alternative — refusing while the block holds anything — makes clearing a
    /// mis-created block a session-by-session chore. The confirmation that
    /// names the count belongs in the front end, and the count comes back from
    /// here so it can be checked against what was actually removed.
    ///
    /// <b>The order is load-bearing.</b> Sessions go first and the block
    /// document last, so an interrupted cascade leaves a block that still lists
    /// and still opens, holding fewer sessions than it did. Removing the block
    /// first would leave its sessions in the partition with nothing pointing at
    /// them — <c>ListSessionsAsync</c> filters on <c>mesoId</c>, so they would
    /// be unreachable and still paid for. Re-running finishes the job either
    /// way, which is what makes this safe to retry.
    ///
    /// It is not one transaction. Cosmos caps a batch at 100 operations and a
    /// block can hold up to 480 sessions — 48 cells, ten sessions to a date —
    /// so this is batches of 100 applied in order. Each batch is atomic; the
    /// sequence is resumable rather than atomic, which the ordering above is
    /// what makes acceptable.
    ///
    /// Each batch is 99 sessions and one patch to the block taking them off its
    /// counters, rather than 100 sessions. A finished cascade deletes the
    /// counters with the block and would not need it; an interrupted one leaves
    /// a block that still lists, and without the patch it would list with the
    /// count it had before the delete started.
    ///
    /// <b>Every write is guarded on the block's ETag</b>, chained from one
    /// batch to the next: the first batch carries the ETag the block was read
    /// under before its sessions were listed, each later one the ETag the
    /// previous patch left, and the final delete of the block the last of them.
    /// That is what closes the gap between listing the sessions and deleting
    /// the block. Start writes the block — the session and its
    /// <c>sessionCount</c> going up are one batch — so a workout started on
    /// another device in that gap used to survive the cascade, filed under a
    /// block about to stop existing: unreachable from every list that reads a
    /// block's sessions, and still paid for. Now anything that writes the block
    /// in between fails the next batch with a 412 and nothing in it applies,
    /// and the cascade reads the block again, lists its sessions again and
    /// carries on from there. A session deleted under it — a 404 on one of its
    /// deletes — is the same story and gets the same answer.
    ///
    /// Bounded at <see cref="MaxDeleteAttempts"/> passes, because a block that
    /// keeps changing is a workout being logged into it right now. Then it is a
    /// 412 like <see cref="DeleteSessionAsync"/>'s, with whatever was already
    /// deleted staying deleted — the same state an interrupted cascade leaves,
    /// and finished the same way, by retrying.
    /// </summary>
    public async Task<MesocycleDeletion> DeleteMesocycleAsync(
        string objectId,
        string mesoId,
        CancellationToken cancellationToken)
    {
        var partition = new PartitionKey(objectId);
        var mesoDocumentId = GymIds.Mesocycle(mesoId);
        const int sessionsPerBatch = MaxBatchOperations - 1;

        // Across passes: a pass that loses a race keeps what its earlier
        // batches deleted, and the count the endpoint answers with is all of it.
        var deleted = 0;

        for (var attempt = 0; attempt < MaxDeleteAttempts; attempt++)
        {
            if (await PointReadAsync(objectId, mesoDocumentId, Mesocycle.Read, cancellationToken)
                is not (_, var etag))
            {
                // On a later pass this is a second delete of the same block —
                // a resend racing the original — finishing first. The block is
                // gone either way, and this call did part of the work.
                return attempt == 0 ? MesocycleDeletion.NotFound : new MesocycleDeletion(true, deleted, null);
            }

            var sessionIds = new List<string>();
            var submitted = new List<bool>();

            await RunQueryAsync(
                objectId,
                new QueryDefinition(SessionIdsQuery)
                    .WithParameter("@type", GymIds.SessionType)
                    .WithParameter("@mesoId", mesoId),
                $"Reading the sessions of mesocycle {mesoId} failed.",
                document =>
                {
                    sessionIds.Add(GymDocument.String(document, "id"));
                    submitted.Add(GymDocument.String(document, "status") == GymSession.Submitted);
                },
                cancellationToken);

            var raced = false;

            for (var offset = 0; offset < sessionIds.Count; offset += sessionsPerBatch)
            {
                // Indexed rather than Skip().Take().ToArray(): that form
                // re-walks the list from the front for every chunk and
                // allocates the chunk to walk it, which on a full block — 480
                // sessions, five batches — is work bought for nothing.
                var length = Math.Min(sessionsPerBatch, sessionIds.Count - offset);
                var batch = container.CreateTransactionalBatch(partition);
                var submittedInBatch = 0;

                for (var i = offset; i < offset + length; i++)
                {
                    batch.DeleteItem(sessionIds[i]);
                    submittedInBatch += submitted[i] ? 1 : 0;
                }

                batch.PatchItem(
                    mesoDocumentId,
                    CountChange(-length, -submittedInBatch),
                    new TransactionalBatchPatchItemRequestOptions { IfMatchEtag = etag });

                using var response = await batch.ExecuteAsync(cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    if (LostRace(response))
                    {
                        raced = true;
                        break;
                    }

                    throw Failure(
                        response,
                        $"Deleting {length} sessions of mesocycle {mesoId} failed. The block "
                        + "itself is untouched, so nothing is orphaned and the delete can be retried.");
                }

                deleted += length;

                // The patch is the batch's last operation, and the ETag it left
                // is the block as this cascade knows it — what the next write
                // is guarded on.
                etag = response[length].ETag;
            }

            if (raced)
            {
                continue;
            }

            // Deleting the block you are standing in has to leave the pointer
            // somewhere real. The newest remaining block is the least
            // surprising answer — it is the one the list shows first — and
            // when there is none the property comes off entirely, which is the
            // first-run state every screen already handles.
            var currentMesoId = await ReadCurrentMesoIdAsync(objectId, cancellationToken);
            var repointing = currentMesoId == mesoId;
            string? newCurrent = null;

            if (repointing)
            {
                await RunQueryAsync(
                    objectId,
                    new QueryDefinition(NewestOtherMesocycleQuery)
                        .WithParameter("@type", GymIds.MesocycleType)
                        .WithParameter("@exceptId", mesoDocumentId),
                    "Finding the block to repoint the user at failed.",
                    document => newCurrent = GymIds.StripMesocyclePrefix(GymDocument.String(document, "id")),
                    cancellationToken);
            }

            var final = container.CreateTransactionalBatch(partition);
            final.DeleteItem(mesoDocumentId, new TransactionalBatchItemRequestOptions { IfMatchEtag = etag });

            using var pointer = repointing ? SerializeUser(objectId, newCurrent) : null;

            if (pointer is not null)
            {
                final.UpsertItemStream(pointer);
            }

            using var finalResponse = await final.ExecuteAsync(cancellationToken);

            if (finalResponse.IsSuccessStatusCode)
            {
                return new MesocycleDeletion(true, deleted, newCurrent);
            }

            if (!LostRace(finalResponse))
            {
                throw Failure(
                    finalResponse,
                    $"Removing mesocycle {mesoId} failed after {deleted} of its sessions were "
                    + "deleted. The block is still there and still current; retrying the delete "
                    + "finishes it.");
            }
        }

        throw new CosmosException(
            $"Deleting mesocycle {mesoId} failed: the block changed {MaxDeleteAttempts} times while it "
            + "was being deleted, which is a workout being logged into it on another device. The "
            + $"{deleted} sessions deleted so far stay deleted and the block is still there; try again.",
            HttpStatusCode.PreconditionFailed,
            subStatusCode: 0,
            activityId: string.Empty,
            requestCharge: 0);
    }

    /// <summary>
    /// Whether a failed batch failed because something else wrote first —
    /// a guard's ETag gone stale, or a document it meant to delete already
    /// deleted — rather than because the write itself was refused. Nothing in
    /// the batch applied either way; the difference is that reading again and
    /// trying again can succeed.
    /// </summary>
    private static bool LostRace(TransactionalBatchResponse response)
    {
        for (var i = 0; i < response.Count; i++)
        {
            if (response[i].StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
            {
                return true;
            }
        }

        return false;
    }

    // -----------------------------------------------------------------------
    // Day templates
    // -----------------------------------------------------------------------

    /// <summary>
    /// Every day plan this user has saved, newest first.
    ///
    /// One single-partition query on an indexed path, and the whole document
    /// each time — see <see cref="TemplatesQuery"/>. An empty list is the
    /// ordinary state for anyone who has not saved one rather than a failure:
    /// the built-in templates come from the CDN and are what the picker shows
    /// regardless.
    /// </summary>
    public async Task<IReadOnlyList<DayTemplate>> ListTemplatesAsync(
        string objectId,
        CancellationToken cancellationToken)
    {
        var templates = new List<DayTemplate>();

        await RunQueryAsync(
            objectId,
            new QueryDefinition(TemplatesQuery).WithParameter("@type", GymIds.TemplateType),
            "Reading this user's day templates failed.",
            document => templates.Add(DayTemplate.Read(document)),
            cancellationToken);

        return templates;
    }

    /// <summary>
    /// Saves a day plan under a name.
    ///
    /// Null means the user is at <see cref="GymLimits.MaxTemplatesPerUser"/>.
    /// The count in front of the write is not a race worth closing with a
    /// transaction: two saves landing at once past the cap writes fifty-one
    /// documents, which is a number rather than a broken state. What the count
    /// is there for is a client saving in a loop, and that it catches.
    ///
    /// Names are not unique and nothing here checks them. Two templates called
    /// "Push" are a thing a person can legitimately want — the id is the
    /// identity, and the list shows what each one holds.
    ///
    /// Which is why a resend needs <paramref name="templateId"/>, the id the
    /// client chose: with it, a save whose answer was lost is found by id and
    /// answered with what it stored, including when it was the one that filled
    /// the last place under the cap. Null mints an id here, and then a resend
    /// is a second template.
    /// </summary>
    public async Task<DayTemplate?> CreateTemplateAsync(
        string objectId,
        string name,
        IReadOnlyList<PlannedExercise> plan,
        CancellationToken cancellationToken,
        string? templateId = null)
    {
        var count = await CountAsync(
            objectId,
            GymIds.TemplateType,
            "Counting this user's day templates failed.",
            cancellationToken);

        if (count >= GymLimits.MaxTemplatesPerUser)
        {
            return templateId is null
                ? null
                : await ReadTemplateAsync(objectId, templateId, cancellationToken);
        }

        templateId ??= GymIds.NewTemplateId();

        using var payload = SerializeTemplate(objectId, templateId, name, plan);

        using var response = await container.CreateItemStreamAsync(
            payload,
            new PartitionKey(objectId),
            WriteOptions,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Conflict
            && await ReadTemplateAsync(objectId, templateId, cancellationToken) is { } stored)
        {
            return stored;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw Failure(response, $"Saving the day template '{name}' failed.");
        }

        return new DayTemplate(templateId, name, plan);
    }

    private async Task<DayTemplate?> ReadTemplateAsync(
        string objectId,
        string templateId,
        CancellationToken cancellationToken) =>
        (await PointReadAsync(objectId, templateId, DayTemplate.Read, cancellationToken))?.Value;

    /// <summary>
    /// Re-saves a template: a new name, a new plan, or both.
    ///
    /// A replace rather than a patch, because both fields are always sent — see
    /// <see cref="GymRequests.TryReadTemplate"/> — and a replace of an id that
    /// is not there answers 404 by itself. That is the guard, and it costs no
    /// read in front of the write.
    ///
    /// False means there is no such template in this user's partition. Nothing
    /// cascades either way: a day filled from this template copied the exercises
    /// when it was applied and does not change now.
    /// </summary>
    public async Task<bool> ReplaceTemplateAsync(
        string objectId,
        string templateId,
        string name,
        IReadOnlyList<PlannedExercise> plan,
        CancellationToken cancellationToken)
    {
        using var payload = SerializeTemplate(objectId, templateId, name, plan);

        using var response = await container.ReplaceItemStreamAsync(
            payload,
            templateId,
            new PartitionKey(objectId),
            WriteOptions,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw Failure(response, $"Re-saving day template {templateId} failed.");
        }

        return true;
    }

    /// <summary>
    /// Removes a saved template. False means it was not there.
    ///
    /// No cascade and nothing to warn about, unlike
    /// <see cref="DeleteMesocycleAsync"/>: applying a template copies its
    /// exercises into a day, so nothing anywhere points back at this document
    /// and deleting it cannot take a planned day or a logged session with it.
    /// </summary>
    public async Task<bool> DeleteTemplateAsync(
        string objectId,
        string templateId,
        CancellationToken cancellationToken)
    {
        using var response = await container.DeleteItemStreamAsync(
            templateId,
            new PartitionKey(objectId),
            WriteOptions,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw Failure(response, $"Deleting day template {templateId} failed.");
        }

        return true;
    }

    // -----------------------------------------------------------------------
    // Favourites and recently used
    // -----------------------------------------------------------------------

    /// <summary>
    /// The user's favourites and recently used exercises, in one point read.
    /// A missing document is the empty lists, not a failure.
    /// </summary>
    public async Task<ExercisePreferences> ReadPreferencesAsync(
        string objectId,
        CancellationToken cancellationToken) =>
        (await PointReadAsync(objectId, GymIds.Preferences(objectId), ExercisePreferences.Read, cancellationToken))
            ?.Value
        ?? ExercisePreferences.Empty;

    /// <summary>Replaces the favourites, leaving the rest of the document as it is.</summary>
    public Task SetFavoritesAsync(
        string objectId,
        IReadOnlyList<string> favorites,
        CancellationToken cancellationToken) =>
        WritePreferenceAsync(
            objectId,
            "favorites",
            favorites,
            ExercisePreferences.Empty with { Favorites = favorites },
            cancellationToken);

    /// <summary>
    /// Replaces the lifter's profile, leaving the two lists as they are. An
    /// empty profile is still written — as <c>{}</c> — so clearing every field
    /// is the same patch as filling them in.
    /// </summary>
    public Task SetProfileAsync(
        string objectId,
        LifterProfile profile,
        CancellationToken cancellationToken) =>
        WritePreferenceAsync(
            objectId,
            "profile",
            ProfileValue(profile),
            ExercisePreferences.Empty with { Profile = profile },
            cancellationToken);

    /// <summary>
    /// Replaces the saved gyms, leaving the rest of the document as it is.
    /// An empty list is written as one, so clearing them is the same patch.
    /// </summary>
    public Task SetGymsAsync(
        string objectId,
        IReadOnlyList<SavedGym> gyms,
        CancellationToken cancellationToken) =>
        WritePreferenceAsync(
            objectId,
            "gyms",
            gyms.Select(gym => new Dictionary<string, object> { ["name"] = gym.Name, ["has"] = gym.Has }).ToList(),
            ExercisePreferences.Empty with { Gyms = gyms },
            cancellationToken);

    /// <summary>
    /// Replaces the user's own swaps, leaving the rest of the document as it
    /// is. The same arrangement as the gyms above.
    /// </summary>
    public Task SetSwapsAsync(
        string objectId,
        IReadOnlyList<SwapPreference> swaps,
        CancellationToken cancellationToken) =>
        WritePreferenceAsync(
            objectId,
            "swaps",
            swaps
                .Select(swap => new Dictionary<string, object> { ["exerciseName"] = swap.ExerciseName, ["to"] = swap.To })
                .ToList(),
            ExercisePreferences.Empty with { Swaps = swaps },
            cancellationToken);

    /// <summary>
    /// Puts a finished workout's exercises at the front of the recent list.
    ///
    /// A read and a patch, not a transaction. Two workouts submitted in the
    /// same instant could each write a list missing the other's exercises, and
    /// the next workout puts them back; a lock would cost more than the order
    /// of a picker section is worth.
    /// </summary>
    public async Task RecordRecentAsync(
        string objectId,
        IReadOnlyList<string> lifted,
        CancellationToken cancellationToken)
    {
        if (lifted.Count == 0)
        {
            return;
        }

        var preferences = await ReadPreferencesAsync(objectId, cancellationToken);
        var recent = preferences.RecentAfter(lifted);

        await WritePreferenceAsync(
            objectId,
            "recent",
            recent,
            ExercisePreferences.Empty with { Recent = recent },
            cancellationToken);
    }

    /// <summary>
    /// Sets one field on the preferences document: a patch of that field
    /// alone, so the others are never rewritten from a stale copy. The first
    /// write creates the document instead — as <paramref name="created"/>,
    /// which holds this field's value and nothing else — and a create that
    /// loses a race with another first write falls back to the patch it would
    /// otherwise have been.
    ///
    /// <paramref name="value"/> goes through the CosmosClient's own serializer
    /// — a list of strings, or dictionaries like the ones
    /// <see cref="ProfileValue"/> builds, for the reason
    /// <see cref="DayValues"/> gives.
    /// </summary>
    private async Task WritePreferenceAsync(
        string objectId,
        string field,
        object value,
        ExercisePreferences created,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using (var patched = await container.PatchItemStreamAsync(
                GymIds.Preferences(objectId),
                new PartitionKey(objectId),
                [PatchOperation.Set("/" + field, value)],
                new PatchItemRequestOptions { EnableContentResponseOnWrite = false },
                cancellationToken))
            {
                if (patched.IsSuccessStatusCode)
                {
                    return;
                }

                if (patched.StatusCode != HttpStatusCode.NotFound)
                {
                    throw Failure(patched, $"Saving this user's {field} failed.");
                }
            }

            using var payload = SerializePreferences(objectId, created);

            using var inserted = await container.CreateItemStreamAsync(
                payload,
                new PartitionKey(objectId),
                WriteOptions,
                cancellationToken);

            if (inserted.IsSuccessStatusCode)
            {
                return;
            }

            if (inserted.StatusCode != HttpStatusCode.Conflict)
            {
                throw Failure(inserted, $"Saving this user's {field} failed.");
            }
        }

        throw new InvalidOperationException(
            $"Saving this user's {field} found the preferences document neither present nor "
            + "absent twice in a row, which only a concurrent delete could cause and nothing here deletes it.");
    }

    // -----------------------------------------------------------------------
    // Custom exercises
    // -----------------------------------------------------------------------

    /// <summary>
    /// Every exercise this user has described, by name. One single-partition
    /// query on an indexed path; sorted here — see <see cref="ExercisesQuery"/>.
    /// </summary>
    public async Task<IReadOnlyList<CustomExercise>> ListExercisesAsync(
        string objectId,
        CancellationToken cancellationToken)
    {
        var exercises = new List<CustomExercise>();

        await RunQueryAsync(
            objectId,
            new QueryDefinition(ExercisesQuery).WithParameter("@type", GymIds.ExerciseType),
            "Reading this user's custom exercises failed.",
            document => exercises.Add(CustomExercise.Read(document)),
            cancellationToken);

        exercises.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        return exercises;
    }

    /// <summary>
    /// Describes a new exercise.
    ///
    /// The cap is counted in front of the write, as a template's is, and for
    /// the same reason that race is not worth a transaction. Uniqueness is not
    /// counted at all: the id is the name's (see <see cref="GymIds.Exercise"/>),
    /// so a second exercise with the same name is Cosmos refusing a duplicate
    /// id, which also makes a retried create harmless.
    /// </summary>
    public async Task<ExerciseCreation> CreateExerciseAsync(
        string objectId,
        CustomExercise exercise,
        CancellationToken cancellationToken)
    {
        var count = await CountAsync(
            objectId,
            GymIds.ExerciseType,
            "Counting this user's custom exercises failed.",
            cancellationToken);

        if (count >= GymLimits.MaxExercisesPerUser)
        {
            return ExerciseCreation.Limit;
        }

        using var payload = SerializeExercise(objectId, exercise);

        using var response = await container.CreateItemStreamAsync(
            payload,
            new PartitionKey(objectId),
            WriteOptions,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            return ExerciseCreation.Exists;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw Failure(response, $"Saving the custom exercise '{exercise.Name}' failed.");
        }

        return ExerciseCreation.Created;
    }

    /// <summary>
    /// Re-describes an exercise in place. A replace, so a missing id answers
    /// 404 by itself with no read in front of it — the template's arrangement.
    /// The caller has already checked the name still hashes to the id, so this
    /// can only change the description, never which exercise it describes.
    /// </summary>
    public async Task<bool> ReplaceExerciseAsync(
        string objectId,
        CustomExercise exercise,
        CancellationToken cancellationToken)
    {
        using var payload = SerializeExercise(objectId, exercise);

        using var response = await container.ReplaceItemStreamAsync(
            payload,
            exercise.Id,
            new PartitionKey(objectId),
            WriteOptions,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw Failure(response, $"Re-saving custom exercise {exercise.Id} failed.");
        }

        return true;
    }

    /// <summary>
    /// Removes a description. False means it was not there. Nothing cascades:
    /// plans and sessions hold the name, not this document, so they keep it.
    /// </summary>
    public async Task<bool> DeleteExerciseAsync(
        string objectId,
        string exerciseId,
        CancellationToken cancellationToken)
    {
        using var response = await container.DeleteItemStreamAsync(
            exerciseId,
            new PartitionKey(objectId),
            WriteOptions,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw Failure(response, $"Deleting custom exercise {exerciseId} failed.");
        }

        return true;
    }

    // -----------------------------------------------------------------------
    // Sessions
    // -----------------------------------------------------------------------

    public async Task<GymSession?> ReadSessionAsync(
        string objectId,
        string sessionId,
        CancellationToken cancellationToken) =>
        (await PointReadAsync(objectId, sessionId, GymSession.Read, cancellationToken))?.Value;

    /// <summary>
    /// Starts a workout, or hands back the one already open for today.
    ///
    /// Create rather than upsert, and the 409 is the interesting half. An
    /// upsert at <c>session_{today}</c> would silently destroy a session
    /// already logged on this date, which is the worse failure the data model
    /// specifically relaxed a rule to avoid — tapping the wrong cell should
    /// produce a duplicate the UI can show and delete, not an overwrite.
    ///
    /// So a collision is resolved by what the existing document is:
    ///
    /// <list type="bullet">
    /// <item>A draft on the same cell is <em>this</em> session, reopened. The
    /// app was backgrounded, or Start was tapped twice. It comes back as-is
    /// with everything already logged in it, which is what makes Start safe to
    /// retry on a bad connection.</item>
    /// <item>Anything else — a submitted session, or a draft on a different day
    /// of the block — is a second workout on the same date, and gets the next
    /// suffix.</item>
    /// </list>
    ///
    /// The create and the block's <c>sessionCount</c> going up are one
    /// transactional batch, so they cannot come apart. That is also what keeps
    /// the collision handling above safe for the counter: a 409 on the create
    /// fails the whole batch, so a retried Start that resumes its own draft
    /// counts it once, however many times it is sent.
    ///
    /// A null session in the result means the date is full, which is a client
    /// that has lost the id it was given rather than a real training day — or,
    /// with <see cref="SessionCreation.BlockMissing"/>, that the block was
    /// deleted between the endpoint reading it and this write.
    ///
    /// A null <paramref name="mesoId"/> starts a freestanding session, with no
    /// week and no day. There is no block to count it on, so the batch is the
    /// create alone. The collision rule is the same: a freestanding draft on
    /// this date is resumed, and anything else — including a draft in a block —
    /// is another workout and gets the next suffix.
    /// </summary>
    public async Task<SessionCreation> CreateSessionAsync(
        string objectId,
        DateOnly date,
        string? mesoId,
        int? week,
        int? dayIndex,
        IReadOnlyList<SessionEntry> seed,
        CancellationToken cancellationToken)
    {
        var ordinal = 1;

        // Two counters rather than one: the ordinal is which id is being tried,
        // and the attempt count is the loop's own bound. They come apart when a
        // create conflicts and the read that follows finds nothing — a delete
        // landed in between — where the same id is worth trying again but the
        // loop must still be guaranteed to end.
        for (var attempt = 0; attempt < MaxSessionsPerDate * 2 && ordinal <= MaxSessionsPerDate; attempt++)
        {
            var sessionId = GymIds.SessionOnDate(date, ordinal);
            var session = new GymSession(sessionId, mesoId, week, dayIndex, GymSession.Draft, seed);

            using var payload = SerializeSession(objectId, session);
            var batch = container.CreateTransactionalBatch(new PartitionKey(objectId))
                .CreateItemStream(payload);

            if (mesoId is not null)
            {
                batch = batch.PatchItem(GymIds.Mesocycle(mesoId), CountChange(sessions: 1, submitted: 0));
            }

            using var response = await batch.ExecuteAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return new SessionCreation(session, Resumed: false);
            }

            if (mesoId is not null && OperationStatus(response, 1) == HttpStatusCode.NotFound)
            {
                return SessionCreation.NoBlock;
            }

            if (OperationStatus(response, 0) != HttpStatusCode.Conflict)
            {
                throw Failure(response, $"Starting session {sessionId} failed.");
            }

            var existing = await ReadSessionAsync(objectId, sessionId, cancellationToken);

            if (existing is null)
            {
                // Conflicted a moment ago and gone now. Try the same id again
                // rather than skipping to a suffix nobody asked for.
                continue;
            }

            if (existing.Status == GymSession.Draft
                && existing.MesoId == mesoId
                && existing.Week == week
                && existing.DayIndex == dayIndex)
            {
                // Returned as it stands, seed ignored. A draft already open has
                // whatever the day's plan gave it when it was created, plus
                // whatever has been logged since — re-seeding it would duplicate
                // the planned exercises every time Start was tapped twice.
                return new SessionCreation(existing, Resumed: true);
            }

            ordinal++;
        }

        return new SessionCreation(null, Resumed: false);
    }

    /// <summary>
    /// Every session in a block, for History and the block map — the same query
    /// rendered two different ways.
    ///
    /// <paramref name="withEntries"/> keeps the sets on each summary instead of
    /// dropping them once the totals are derived. It changes nothing about the
    /// read: <see cref="SessionsQuery"/> projects <c>c.entries</c> in either
    /// case, because the totals are derived rather than stored and deriving
    /// them means pulling the sets. So the whole block's sets in one answer
    /// costs exactly what the block map already costs, and the alternative —
    /// the client opening each session in turn — is a point read per session
    /// on top of this query having already read every one of them.
    /// </summary>
    public async Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(
        string objectId,
        string mesoId,
        CancellationToken cancellationToken,
        bool withEntries = false)
    {
        var sessions = new List<SessionSummary>();

        await RunQueryAsync(
            objectId,
            new QueryDefinition(SessionsQuery)
                .WithParameter("@type", GymIds.SessionType)
                .WithParameter("@mesoId", mesoId),
            $"Reading the sessions of mesocycle {mesoId} failed.",
            document => sessions.Add(SessionSummary.Read(document, withEntries)),
            cancellationToken);

        return sessions;
    }

    /// <summary>
    /// Every session logged from <paramref name="from"/> to
    /// <paramref name="to"/>, both days included, newest first — block and
    /// freestanding alike, each summary naming its block when it has one. See
    /// <see cref="SessionsBetweenQuery"/>. The endpoint bounds the range, which
    /// is what keeps this one page of a few hundred small documents at most.
    /// </summary>
    public async Task<IReadOnlyList<SessionSummary>> ListSessionsBetweenAsync(
        string objectId,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken,
        bool withEntries = false)
    {
        var sessions = new List<SessionSummary>();

        await RunQueryAsync(
            objectId,
            new QueryDefinition(SessionsBetweenQuery)
                .WithParameter("@type", GymIds.SessionType)
                .WithParameter("@from", GymIds.SessionOnDate(from, 1))
                .WithParameter("@until", GymIds.SessionOnDate(to.AddDays(1), 1)),
            $"Reading the sessions from {from:yyyy-MM-dd} to {to:yyyy-MM-dd} failed.",
            document => sessions.Add(SessionSummary.Read(document, withEntries, withBlock: true)),
            cancellationToken);

        return sessions;
    }

    /// <summary>
    /// Flips a draft to submitted, and counts it on its block.
    ///
    /// The patch to the session and the increment of the block's
    /// <c>submittedCount</c> are one transactional batch, and that is what
    /// answers the obvious worry about a stored count — drift. They are in the
    /// same partition, so they land together or not at all; there is no state
    /// in which the session is submitted and the block does not know.
    ///
    /// A retried submit must still count once, and a bare <c>set</c> would not
    /// do that on its own: it is idempotent, but the increment beside it is
    /// not. So the patch carries a filter predicate — it applies only while the
    /// session is still a draft — and a resend that finds it already submitted
    /// fails the whole batch with a 412, increment included. That 412 is the
    /// retry case, and it answers with the session as it stands, the same as
    /// the first attempt would have.
    ///
    /// The read in front is what names the block to count against, and it
    /// answers the common resend without writing anything at all.
    ///
    /// Null means there is no such session in this user's partition. Otherwise
    /// the session as it now stands — Cosmos echoes the patched document back
    /// when asked, so planning a day from it afterwards costs no second read.
    /// </summary>
    public async Task<GymSession?> SubmitAsync(
        string objectId,
        string sessionId,
        CancellationToken cancellationToken)
    {
        var session = await ReadSessionAsync(objectId, sessionId, cancellationToken);

        if (session is null || session.Status == GymSession.Submitted)
        {
            return session;
        }

        using var response = await WriteCountedAsync(
            objectId,
            session.MesoId,
            batch => batch.PatchItem(
                sessionId,
                [PatchOperation.Set("/status", GymSession.Submitted)],
                new TransactionalBatchPatchItemRequestOptions
                {
                    FilterPredicate = $"FROM c WHERE c.status = '{GymSession.Draft}'",
                    EnableContentResponseOnWrite = true,
                }),
            CountChange(sessions: 0, submitted: 1),
            cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            if (response[0].ResourceStream is not { } content)
            {
                return await ReadSessionAsync(objectId, sessionId, cancellationToken);
            }

            using var document = await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken);

            return GymSession.Read(document.RootElement);
        }

        return OperationStatus(response, 0) switch
        {
            // Submitted by something else between the read and the batch — a
            // resend racing the original. Nothing was counted twice.
            HttpStatusCode.PreconditionFailed =>
                await ReadSessionAsync(objectId, sessionId, cancellationToken),

            // Deleted in the same gap.
            HttpStatusCode.NotFound => null,

            _ => throw Failure(response, $"Submitting session {sessionId} failed."),
        };
    }

    /// <summary>
    /// Deletes a session outright, and takes it off its block's counters.
    ///
    /// The one destructive operation in the app, and it exists because the data
    /// model chose duplicates over overwrites: a cell can collect two sessions
    /// logged on different days, so there has to be a way to remove the one
    /// that was a mistake. Nothing else deletes anything.
    ///
    /// The read in front says which counters to take one off — a submitted
    /// session comes off both, a draft only off <c>sessionCount</c> — and the
    /// delete is guarded on the ETag that read returned, so the status the
    /// decision was made on is the status that was deleted. A set logged in
    /// between changes the ETag too, which is harmless: the 412 it causes is
    /// answered by reading again and deleting once more.
    /// </summary>
    public async Task<bool> DeleteSessionAsync(
        string objectId,
        string sessionId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (await PointReadAsync(objectId, sessionId, GymSession.Read, cancellationToken)
                is not (var session, var etag))
            {
                return false;
            }

            using var response = await WriteCountedAsync(
                objectId,
                session.MesoId,
                batch => batch.DeleteItem(
                    sessionId,
                    new TransactionalBatchItemRequestOptions { IfMatchEtag = etag }),
                CountChange(sessions: -1, submitted: session.Status == GymSession.Submitted ? -1 : 0),
                cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            switch (OperationStatus(response, 0))
            {
                case HttpStatusCode.NotFound:
                    return false;

                case HttpStatusCode.PreconditionFailed:
                    continue;

                default:
                    throw Failure(response, $"Deleting session {sessionId} failed.");
            }
        }

        throw new CosmosException(
            $"Deleting session {sessionId} failed: it changed twice while it was being deleted, which "
            + "is a workout being logged into it on another device. Nothing was deleted; try again.",
            HttpStatusCode.PreconditionFailed,
            subStatusCode: 0,
            activityId: string.Empty,
            requestCharge: 0);
    }

    /// <summary>
    /// One write to a session, in the same transactional batch as the change
    /// it makes to its block's counters — the block patch always second, so
    /// the session's own result is always at index 0.
    ///
    /// A block that is not there is the one case where the counters are
    /// dropped rather than the write refused. That is a session left behind by
    /// a block delete it raced — which the delete now guards against, but one
    /// that ran before it did can have left one — and refusing to delete or
    /// submit it would make it impossible to clean up; with no block, there is
    /// nothing to count against. Start does not come through here, because a session started
    /// in a block that has gone should not exist at all.
    ///
    /// A freestanding session — a null <paramref name="mesoId"/> — has no block
    /// and no counters, so its write goes as a batch of one. Still a batch, so
    /// the caller reads the session's result at index 0 either way.
    /// </summary>
    private async Task<TransactionalBatchResponse> WriteCountedAsync(
        string objectId,
        string? mesoId,
        Func<TransactionalBatch, TransactionalBatch> write,
        IReadOnlyList<PatchOperation> counts,
        CancellationToken cancellationToken)
    {
        var partition = new PartitionKey(objectId);

        if (mesoId is null)
        {
            return await write(container.CreateTransactionalBatch(partition)).ExecuteAsync(cancellationToken);
        }

        var response = await write(container.CreateTransactionalBatch(partition))
            .PatchItem(GymIds.Mesocycle(mesoId), counts)
            .ExecuteAsync(cancellationToken);

        if (response.IsSuccessStatusCode || OperationStatus(response, 1) != HttpStatusCode.NotFound)
        {
            return response;
        }

        response.Dispose();

        return await write(container.CreateTransactionalBatch(partition)).ExecuteAsync(cancellationToken);
    }

    /// <summary>
    /// The patch that moves a block's counters, as one operation per counter
    /// that changes.
    /// </summary>
    private static PatchOperation[] CountChange(int sessions, int submitted) =>
        (sessions, submitted) switch
        {
            (0, _) => [PatchOperation.Increment("/submittedCount", submitted)],
            (_, 0) => [PatchOperation.Increment("/sessionCount", sessions)],
            _ =>
            [
                PatchOperation.Increment("/sessionCount", sessions),
                PatchOperation.Increment("/submittedCount", submitted),
            ],
        };

    /// <summary>
    /// What one operation in a batch answered. A failed batch reports the
    /// operation that failed with its own status and every other one as 424;
    /// a batch refused as a whole — throttled, say — carries no per-operation
    /// results, and its own status stands for all of them.
    /// </summary>
    private static HttpStatusCode OperationStatus(TransactionalBatchResponse response, int index) =>
        index < response.Count ? response[index].StatusCode : response.StatusCode;

    /// <summary>
    /// Drags one exercise from one position to another.
    ///
    /// Unlike the hot-path appends below, this reads the session first. That
    /// is deliberate: a drag happens once, not thirty times a session, and the
    /// entry being moved carries its sets with it — replaying a client's own
    /// copy of the array back at Cosmos would silently drop a set logged
    /// against it moments earlier by another device. Reading first and writing
    /// the whole document back under an ETag is the same trade
    /// <see cref="DeleteMesocycleAsync"/> makes for a rarer, heavier operation:
    /// an RU or two, for an answer that cannot be wrong.
    ///
    /// <paramref name="exerciseName"/> is what the caller believes sits at
    /// <paramref name="from"/>, and it is how a retry after a lost response is
    /// told apart from a fresh drag without needing an id on the entry itself:
    ///
    /// <list type="bullet">
    /// <item>If the entry at <c>from</c> is still that exercise, the move has
    /// not happened yet — apply it.</item>
    /// <item>Otherwise, if the entry at <c>to</c> is already that exercise,
    /// this exact move already landed — the lost response case — and nothing
    /// is written a second time.</item>
    /// <item>Otherwise the session changed in some other way since the
    /// client's snapshot — an exercise added or removed — and the client is
    /// told to resync rather than have the wrong entry moved.</item>
    /// </list>
    /// </summary>
    public async Task<ReorderOutcome> ReorderEntryAsync(
        string objectId,
        string sessionId,
        int from,
        int to,
        string exerciseName,
        int expectedEntryCount,
        CancellationToken cancellationToken)
    {
        if (await PointReadAsync(objectId, sessionId, GymSession.Read, cancellationToken)
            is not (var session, var etag))
        {
            return new ReorderOutcome(ReorderResult.SessionNotFound, null);
        }

        var entries = session.Entries;

        if (entries.Count != expectedEntryCount || from >= entries.Count || to >= entries.Count)
        {
            return new ReorderOutcome(ReorderResult.Conflict, session);
        }

        if (entries[from].ExerciseName != exerciseName)
        {
            // Not sitting where the caller expects. Either this is the retry
            // of a move that already landed — in which case the exercise is
            // now at `to` — or the session changed underneath it some other
            // way, which is a real conflict either way the check below falls.
            return entries[to].ExerciseName == exerciseName
                ? new ReorderOutcome(ReorderResult.AlreadyApplied, session)
                : new ReorderOutcome(ReorderResult.Conflict, session);
        }

        if (from == to)
        {
            return new ReorderOutcome(ReorderResult.Applied, session);
        }

        var reordered = Reordered(entries, from, to);
        var updated = session with { Entries = reordered };

        // A false here is something else having written the session between
        // the read above and this write — a set logged mid-drag, most likely.
        // The client's own retry-on-409 path (already needed for the hot-path
        // writes) is what resolves this: re-read, and either the drag still
        // applies or it does not.
        return await ReplaceSessionAsync(
            objectId,
            updated,
            etag,
            $"Moving entry {from} to {to} in session {sessionId} failed.",
            cancellationToken)
            ? new ReorderOutcome(ReorderResult.Applied, updated)
            : new ReorderOutcome(ReorderResult.Conflict, null);
    }

    /// <summary>
    /// Standard array-move semantics: the entry at <paramref name="from"/> is
    /// removed and reinserted at <paramref name="to"/>, so <paramref
    /// name="to"/> is where it lands rather than an entry it swaps with. The
    /// front end's own reorder hook uses the identical convention, so the pair
    /// a drag produces is the pair this expects.
    /// </summary>
    private static IReadOnlyList<SessionEntry> Reordered(
        IReadOnlyList<SessionEntry> entries,
        int from,
        int to)
    {
        var next = entries.ToList();
        var moved = next[from];

        next.RemoveAt(from);
        next.Insert(to, moved);

        return next;
    }

    /// <summary>
    /// Takes an exercise back out of a session, and only while it holds no
    /// sets.
    ///
    /// The emptiness is the point rather than a convenience for the client.
    /// Everywhere else this API refuses to destroy a logged workout — a
    /// re-logged day files a second session rather than overwriting the first —
    /// and an entry with sets against it is a logged workout. So this removes
    /// the thing that was added by mistake and nothing else: an exercise that
    /// was picked, or seeded from the plan, and never lifted.
    ///
    /// Read-then-replace under an ETag, like <see cref="ReorderEntryAsync"/>
    /// and for the same reasons. It happens once or twice a session rather
    /// than thirty times, so it can afford the read; and a guarded blind patch
    /// could not check <em>which</em> exercise is being removed, because a
    /// filter predicate would have to carry the name as a SQL literal with the
    /// user's own text inside it.
    ///
    /// <paramref name="exerciseName"/> is what the caller believes sits at
    /// <paramref name="entryIndex"/>, and it is what tells a retry after a lost
    /// response apart from a request built on a stale copy: one fewer entry
    /// than the caller counted, with that exercise no longer at that index, is
    /// this delete having already landed.
    /// </summary>
    public async Task<RemoveEntryOutcome> RemoveEntryAsync(
        string objectId,
        string sessionId,
        int entryIndex,
        string exerciseName,
        int expectedEntryCount,
        CancellationToken cancellationToken)
    {
        if (await PointReadAsync(objectId, sessionId, GymSession.Read, cancellationToken)
            is not (var session, var etag))
        {
            return new RemoveEntryOutcome(RemoveEntryResult.SessionNotFound, null);
        }

        var entries = session.Entries;
        var stillThere = entryIndex < entries.Count
            && entries[entryIndex].ExerciseName == exerciseName;

        if (!stillThere && entries.Count == expectedEntryCount - 1)
        {
            // One short of what the caller counted, and the exercise it named
            // is not where it was: this delete landed and only the answer was
            // lost. Success, the same as an alreadyRecorded set.
            return new RemoveEntryOutcome(RemoveEntryResult.AlreadyRemoved, session);
        }

        if (!stillThere || entries.Count != expectedEntryCount)
        {
            return new RemoveEntryOutcome(RemoveEntryResult.Conflict, session);
        }

        if (entries[entryIndex].Sets.Count > 0)
        {
            return new RemoveEntryOutcome(RemoveEntryResult.NotEmpty, session);
        }

        var updated = session with
        {
            Entries = entries.Where((_, index) => index != entryIndex).ToArray(),
        };

        // A false here is a set logged against this session between the read
        // and the write — conceivably against this very entry, which is
        // exactly what the emptiness check is there to protect. The client
        // re-reads and decides again.
        return await ReplaceSessionAsync(
            objectId,
            updated,
            etag,
            $"Removing entry {entryIndex} from session {sessionId} failed.",
            cancellationToken)
            ? new RemoveEntryOutcome(RemoveEntryResult.Applied, updated)
            : new RemoveEntryOutcome(RemoveEntryResult.Conflict, null);
    }

    /// <summary>
    /// Swaps one exercise for another — the machine is taken, so the planned
    /// one becomes something that is free.
    ///
    /// What the swap writes is <see cref="GymSession.WithSwap"/>'s decision:
    /// an exercise with nothing logged is replaced in place, and one that was
    /// lifted keeps its sets and gets the substitute inserted after it. So no
    /// set is ever lost, and none is moved unless the caller says the sets were
    /// lifted on the substitute: <paramref name="withSets"/>, which replaces
    /// the exercise in place and carries its sets across — correcting the
    /// name the sets were logged under, on a finished workout or a draft alike.
    ///
    /// The shape is the client's to state rather than the server's to
    /// discover: <paramref name="expectedSetCount"/> is how many sets the
    /// caller believes the exercise holds, and the swap applies only while that
    /// is true. Without it, a set tapped a moment before the swap and still in
    /// flight would land <em>after</em> an in-place replace — on the
    /// substitute, under a name it was not lifted on. With it, the swap that
    /// raced the set is refused and the client re-reads. The same count is what
    /// makes <paramref name="withSets"/> move exactly the sets the caller saw.
    ///
    /// Read-then-replace under an ETag, like <see cref="ReorderEntryAsync"/>
    /// and for the same reasons: it happens a handful of times a session, the
    /// guard has to check a name, and a retry after a lost response has to be
    /// told apart from a fresh swap:
    ///
    /// <list type="bullet">
    /// <item>The exercise is where and as the caller describes — apply.</item>
    /// <item>The substitute is already in the slot, or already straight after
    /// the original with one more entry than the caller counted — this swap
    /// landed and only the answer was lost.</item>
    /// <item>Anything else — the session changed some other way. Nothing is
    /// written, and the client re-reads.</item>
    /// </list>
    /// </summary>
    public async Task<SwapOutcome> SwapEntryAsync(
        string objectId,
        string sessionId,
        int entryIndex,
        string exerciseName,
        int expectedEntryCount,
        int expectedSetCount,
        string to,
        bool withSets,
        CancellationToken cancellationToken)
    {
        if (await PointReadAsync(objectId, sessionId, GymSession.Read, cancellationToken)
            is not (var session, var etag))
        {
            return SwapOutcome.SessionNotFound;
        }

        // In place when there is nothing to keep behind, or when what there is
        // goes with the swap; inserted after the original otherwise.
        var inPlace = expectedSetCount == 0 || withSets;

        var entries = session.Entries;
        var asDescribed = entries.Count == expectedEntryCount
            && entryIndex < entries.Count
            && entries[entryIndex].ExerciseName == exerciseName
            && entries[entryIndex].Sets.Count == expectedSetCount;

        if (!asDescribed)
        {
            var replacedAlready = inPlace
                && entries.Count == expectedEntryCount
                && entryIndex < entries.Count
                && entries[entryIndex].ExerciseName == to;

            if (replacedAlready)
            {
                return new SwapOutcome(SwapResult.AlreadyApplied, session, entryIndex, Replaced: true);
            }

            var insertedAlready = !inPlace
                && entries.Count == expectedEntryCount + 1
                && entryIndex + 1 < entries.Count
                && entries[entryIndex].ExerciseName == exerciseName
                && entries[entryIndex + 1].ExerciseName == to;

            return insertedAlready
                ? new SwapOutcome(SwapResult.AlreadyApplied, session, entryIndex + 1, Replaced: false)
                : new SwapOutcome(SwapResult.Conflict, session, entryIndex, Replaced: false);
        }

        // Inserting adds an entry, so it is held to the same ceiling the picker
        // is. Replacing in place cannot grow the session and never meets it.
        if (!inPlace && entries.Count >= GymLimits.MaxEntriesPerSession)
        {
            return new SwapOutcome(SwapResult.SessionFull, session, entryIndex, Replaced: false);
        }

        var (swapped, at, replaced) = session.WithSwap(entryIndex, to, withSets);
        var updated = session with { Entries = swapped };

        return await ReplaceSessionAsync(
            objectId,
            updated,
            etag,
            $"Swapping '{exerciseName}' for '{to}' in session {sessionId} failed.",
            cancellationToken)
            ? new SwapOutcome(SwapResult.Applied, updated, at, replaced)
            : new SwapOutcome(SwapResult.Conflict, null, entryIndex, Replaced: false);
    }

    /// <summary>
    /// Replaces one logged set with corrected values — a weight mistyped, the
    /// reps miscounted, an RPE that was not what the set felt like.
    ///
    /// In place, so the set keeps its position: deleting and re-logging it would
    /// move a corrected first set to the bottom of the list, and order is read
    /// downstream. Nothing derived needs touching afterwards — volume, average
    /// RPE and every top set are summed from the sets on the way out, so the
    /// next read of anything is already right.
    ///
    /// Guarded on which exercise sits at <paramref name="entryIndex"/> and how
    /// many sets it holds, the two things that change what a set index points
    /// at: a drag on another device moves the entry, and a delete shifts the
    /// sets. Either one since the caller's snapshot is a conflict rather than
    /// an edit to the wrong set. A retry needs no guard of its own — writing the
    /// same values twice is the same as writing them once — so a set that
    /// already holds them answers <c>AlreadyApplied</c> and writes nothing.
    /// </summary>
    public async Task<EditSetOutcome> EditSetAsync(
        string objectId,
        string sessionId,
        int entryIndex,
        int setIndex,
        string exerciseName,
        int expectedSetCount,
        WorkSet set,
        CancellationToken cancellationToken)
    {
        if (await PointReadAsync(objectId, sessionId, GymSession.Read, cancellationToken)
            is not (var session, var etag))
        {
            return new EditSetOutcome(EditSetResult.SessionNotFound, null);
        }

        var entry = entryIndex < session.Entries.Count ? session.Entries[entryIndex] : null;

        if (entry is null
            || entry.ExerciseName != exerciseName
            || entry.Sets.Count != expectedSetCount
            || setIndex >= entry.Sets.Count)
        {
            return new EditSetOutcome(EditSetResult.Conflict, session);
        }

        if (entry.Sets[setIndex] == set)
        {
            return new EditSetOutcome(EditSetResult.AlreadyApplied, session);
        }

        var updated = session with { Entries = session.WithSet(entryIndex, setIndex, set) };

        return await ReplaceSessionAsync(
            objectId,
            updated,
            etag,
            $"Editing set {setIndex} of entry {entryIndex} in session {sessionId} failed.",
            cancellationToken)
            ? new EditSetOutcome(EditSetResult.Applied, updated)
            : new EditSetOutcome(EditSetResult.Conflict, null);
    }

    /// <summary>
    /// Writes a whole session back under the ETag it was read with — the second
    /// half of every read-then-replace above. False means something else wrote
    /// the session in between and nothing was written here; the caller answers
    /// that as a conflict, and the client re-reads.
    /// </summary>
    private async Task<bool> ReplaceSessionAsync(
        string objectId,
        GymSession session,
        string? etag,
        string failureMessage,
        CancellationToken cancellationToken)
    {
        using var payload = SerializeSession(objectId, session);
        using var response = await container.ReplaceItemStreamAsync(
            payload,
            session.Id,
            new PartitionKey(objectId),
            new ItemRequestOptions { IfMatchEtag = etag, EnableContentResponseOnWrite = false },
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            return false;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw Failure(response, failureMessage);
        }

        return true;
    }

    // -----------------------------------------------------------------------
    // The hot path
    // -----------------------------------------------------------------------

    /// <summary>
    /// Appends an exercise to a session, guarded on how many it already had.
    ///
    /// Same guard as the set append below and for the same reason: the picker
    /// fires this on a tap, over gym wifi, and a retry after a lost response
    /// must not add the exercise twice.
    /// </summary>
    public Task<PatchOutcome> AppendEntryAsync(
        string objectId,
        string sessionId,
        int expectedEntryCount,
        string exerciseName,
        CancellationToken cancellationToken) =>
        PatchGuardedAsync(
            objectId,
            sessionId,
            PatchOperation.Add(
                "/entries/-",
                new Dictionary<string, object?>
                {
                    ["exerciseName"] = exerciseName,
                    ["sets"] = Array.Empty<object>(),
                }),
            $"FROM c WHERE ARRAY_LENGTH(c.entries) = {expectedEntryCount}",
            $"Adding '{exerciseName}' to session {sessionId} failed.",
            session => session.Entries.Count == expectedEntryCount + 1
                && session.Entries[expectedEntryCount].ExerciseName == exerciseName
                    ? PatchOutcome.AlreadyApplied(session.Entries.Count)
                    : PatchOutcome.Conflict(session.Entries.Count),
            cancellationToken);

    /// <summary>
    /// One tap, one patch, no read — the path everything else here is arranged
    /// around.
    ///
    /// <see cref="PatchOperation.Add"/> on <c>/entries/{i}/sets/-</c> appends
    /// server-side, so there is no read RU, no ETag round trip, and no lost
    /// update if two devices are logging the same session.
    ///
    /// <c>add</c> is not idempotent on its own, and the filter predicate is
    /// what makes it safe. The client knows how many sets that entry had before
    /// the tap; if the first attempt did land, the count no longer matches and
    /// Cosmos answers 412 instead of appending a second copy. That is the whole
    /// answer to a lost response on gym wifi — and to offline drafts, since a
    /// queue of set-taps replayed on reconnect is safe by construction rather
    /// than by reconciliation.
    ///
    /// Nothing inside <c>/entries</c> is indexed, so this write is flat in the
    /// number of sets already logged: the last set of a session costs what the
    /// first one did.
    /// </summary>
    public Task<PatchOutcome> AppendSetAsync(
        string objectId,
        string sessionId,
        int entryIndex,
        int expectedSetCount,
        WorkSet set,
        CancellationToken cancellationToken)
    {
        var value = new Dictionary<string, object?>
        {
            ["weightKg"] = set.WeightKg,
            ["reps"] = set.Reps,
        };

        // Written only when it was rated. An absent key and a null read back
        // the same way, and leaving it out keeps a set that carries no RPE from
        // looking like one rated null on purpose.
        if (set.Rpe is { } rpe)
        {
            value["rpe"] = rpe;
        }

        return PatchGuardedAsync(
            objectId,
            sessionId,
            PatchOperation.Add($"/entries/{entryIndex}/sets/-", value),
            $"FROM c WHERE ARRAY_LENGTH(c.entries[{entryIndex}].sets) = {expectedSetCount}",
            $"Logging a set on entry {entryIndex} of session {sessionId} failed.",
            session => ResolveSet(
                session,
                entryIndex,
                landed: sets => sets.Count == expectedSetCount + 1 && sets[expectedSetCount] == set),
            cancellationToken);
    }

    /// <summary>
    /// Removes one set — a mistyped weight, or a set that was never done.
    ///
    /// Guarded the same way as the append, so a retry after a lost response
    /// cannot remove a second set that has since been logged: if the first
    /// attempt landed, the count is one lower than the caller expects and
    /// Cosmos answers 412 rather than removing again.
    /// </summary>
    public Task<PatchOutcome> RemoveSetAsync(
        string objectId,
        string sessionId,
        int entryIndex,
        int setIndex,
        int expectedSetCount,
        CancellationToken cancellationToken) =>
        PatchGuardedAsync(
            objectId,
            sessionId,
            PatchOperation.Remove($"/entries/{entryIndex}/sets/{setIndex}"),
            $"FROM c WHERE ARRAY_LENGTH(c.entries[{entryIndex}].sets) = {expectedSetCount}",
            $"Removing set {setIndex} from entry {entryIndex} of session {sessionId} failed.",
            session => ResolveSet(
                session,
                entryIndex,
                landed: sets => sets.Count == expectedSetCount - 1),
            cancellationToken);

    /// <summary>
    /// One patch under a filter predicate, and the reading of what a 412 meant.
    ///
    /// The predicate makes the write safe to retry; it does not make the answer
    /// self-explanatory. Cosmos says 412 both when the operation already landed
    /// and when the caller's idea of the session is simply wrong — and, because
    /// a predicate over a path that does not exist evaluates to undefined, it
    /// says 412 for an entry index that is out of range too. Those are three
    /// different answers to a client: retry succeeded, resync, and fix your
    /// request.
    ///
    /// So a 412 buys one point read to tell them apart. It costs about an RU
    /// and only happens on the uncommon path — an ordinary tap is the single
    /// patch and nothing else.
    /// </summary>
    private async Task<PatchOutcome> PatchGuardedAsync(
        string objectId,
        string sessionId,
        PatchOperation operation,
        string filterPredicate,
        string failureMessage,
        Func<GymSession, PatchOutcome> resolveConflict,
        CancellationToken cancellationToken)
    {
        var options = new PatchItemRequestOptions
        {
            FilterPredicate = filterPredicate,
            EnableContentResponseOnWrite = false,
        };

        using var response = await container.PatchItemStreamAsync(
            sessionId,
            new PartitionKey(objectId),
            [operation],
            options,
            cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            return PatchOutcome.Applied;
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return PatchOutcome.SessionNotFound;
        }

        if (response.StatusCode != HttpStatusCode.PreconditionFailed)
        {
            throw Failure(response, failureMessage);
        }

        var session = await ReadSessionAsync(objectId, sessionId, cancellationToken);

        return session is null ? PatchOutcome.SessionNotFound : resolveConflict(session);
    }

    /// <summary>
    /// What a 412 on a guard over one entry's sets turned out to mean — with
    /// the extra case that the entry itself may not be there, which a filter
    /// predicate cannot distinguish on its own: a predicate over a path that
    /// does not exist is undefined, and undefined fails the same way a mismatch
    /// does.
    /// </summary>
    private static PatchOutcome ResolveSet(
        GymSession session,
        int entryIndex,
        Func<IReadOnlyList<WorkSet>, bool> landed)
    {
        if (entryIndex >= session.Entries.Count)
        {
            return PatchOutcome.EntryNotFound(session.Entries.Count);
        }

        var sets = session.Entries[entryIndex].Sets;

        return landed(sets)
            ? PatchOutcome.AlreadyApplied(sets.Count)
            : PatchOutcome.Conflict(sets.Count);
    }

    // -----------------------------------------------------------------------
    // Warm-up
    // -----------------------------------------------------------------------

    /// <summary>
    /// A metadata read of the container, for what it costs the client rather
    /// than for what it finds.
    ///
    /// The first operation through a CosmosClient pays for everything behind
    /// it: a managed-identity token, the account's metadata, the container's
    /// properties and partition key ranges, and the JIT of the request path.
    /// <see cref="GymWarmup"/> spends that here, at worker startup, instead of
    /// inside a request.
    ///
    /// Feed ranges rather than a read of the container itself, because they
    /// fill the caches a point read actually consults. In gateway mode the SDK
    /// resolves the container through its collection cache and the partition
    /// key's range through its routing map before sending a document request
    /// (GatewayStoreModel.TryResolvePartitionKeyRangeAsync), and
    /// GetFeedRangesAsync loads both. ReadContainerStreamAsync would answer 200
    /// too, but leave both caches cold for the first request to fill.
    ///
    /// Metadata only, so it reads no document and leaves no 404 in the
    /// account's diagnostics. The identity's grant on db/gym, the built-in
    /// Data Contributor role, carries readMetadata — the same permission every
    /// point read already needs to load those caches. Throws a CosmosException
    /// on failure, as the typed SDK calls do.
    /// </summary>
    public async Task WarmUpAsync(CancellationToken cancellationToken) =>
        await container.GetFeedRangesAsync(cancellationToken);

    // -----------------------------------------------------------------------
    // Reading and writing raw documents
    // -----------------------------------------------------------------------

    /// <summary>
    /// Runs a single-partition query and hands each document to the caller.
    ///
    /// The stream iterator rather than the typed one, for the reason the rest
    /// of this app uses streams: the CosmosClient still serializes with
    /// Newtonsoft by default, and a document read through it would be reshaped
    /// by that serializer's settings on the way past.
    ///
    /// The callback runs inside the page's <c>using</c>, and that is not a
    /// style choice. A JsonElement is a view onto its JsonDocument, so handing
    /// one back out of here — by collecting them into a list, or by yielding —
    /// would hand back a pointer into a buffer that has already gone back to
    /// the pool. Reading what is wanted while the page is alive is what keeps
    /// that from being possible to get wrong.
    /// </summary>
    private async Task RunQueryAsync(
        string objectId,
        QueryDefinition query,
        string failureMessage,
        Action<JsonElement> onDocument,
        CancellationToken cancellationToken)
    {
        var options = new QueryRequestOptions
        {
            PartitionKey = new PartitionKey(objectId),

            // One page is the whole answer, so the iterator below runs once.
            // That was true at 100 for a block's own list — 48 cells at the
            // outside — but not for the reads that came later: a year of
            // History by date is a few hundred sessions, and a block delete
            // reads up to 480 ids. At 100 those were three to five round
            // trips made one after another for what Cosmos will hand over in
            // one. The RU is the same either way; a page costs what its
            // documents cost. Cosmos still caps a page at 4 MB on its own, so
            // this is a ceiling on the count rather than on the size.
            MaxItemCount = 1000,
        };

        using var iterator = container.GetItemQueryStreamIterator(query, requestOptions: options);

        while (iterator.HasMoreResults)
        {
            using var response = await iterator.ReadNextAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                throw Failure(response, failureMessage);
            }

            using var page = await JsonDocument.ParseAsync(
                response.Content,
                cancellationToken: cancellationToken);

            if (!page.RootElement.TryGetProperty("Documents", out var documents)
                || documents.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var document in documents.EnumerateArray())
            {
                onDocument(document);
            }
        }
    }

    /// <summary>
    /// How many documents of <paramref name="type"/> this user has. See
    /// <see cref="CountOfTypeQuery"/>.
    /// </summary>
    private async Task<int> CountAsync(
        string objectId,
        string type,
        string failureMessage,
        CancellationToken cancellationToken)
    {
        var count = 0;

        await RunQueryAsync(
            objectId,
            new QueryDefinition(CountOfTypeQuery).WithParameter("@type", type),
            failureMessage,
            document => count += document.GetInt32(),
            cancellationToken);

        return count;
    }

    /// <summary>
    /// A point read, or null when there is nothing there — read by
    /// <paramref name="read"/> while the document is alive, for the reason
    /// <see cref="RunQueryAsync"/> gives, and handed back with the ETag it was
    /// read under.
    ///
    /// Every point read in this file comes through here. The ETag is for the
    /// writes that go through optimistic concurrency instead of a guarded
    /// patch — a read-then-replace, or the counters' verification — and the
    /// plain reads drop it.
    /// </summary>
    private async Task<(T Value, string? ETag)?> PointReadAsync<T>(
        string objectId,
        string documentId,
        Func<JsonElement, T> read,
        CancellationToken cancellationToken)
    {
        using var response = await container.ReadItemStreamAsync(
            documentId,
            new PartitionKey(objectId),
            cancellationToken: cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw Failure(response, $"Reading {documentId} from db/gym failed.");
        }

        using var document = await JsonDocument.ParseAsync(response.Content, cancellationToken: cancellationToken);

        return (read(document.RootElement), response.Headers.ETag);
    }

    /// <summary>
    /// The pointer document. One point read answers "which block am I in",
    /// which is the first thing every screen needs, and that is its whole job.
    ///
    /// A null <paramref name="mesoId"/> writes the document without the
    /// property rather than with a null in it, because that is the shape
    /// <see cref="ReadCurrentMesoIdAsync"/> already reads as a first run. It
    /// happens when the last block is deleted, and it puts the user back on the
    /// same empty state they started from instead of a third case.
    /// </summary>
    private static MemoryStream SerializeUser(string objectId, string? mesoId) =>
        Serialize(writer =>
        {
            writer.WriteString("id", GymIds.User(objectId));
            writer.WriteString("objectId", objectId);
            writer.WriteString("type", GymIds.UserType);

            if (mesoId is not null)
            {
                writer.WriteString("currentMesoId", mesoId);
            }
        });

    private static MemoryStream SerializeMesocycle(
        string objectId,
        string mesoId,
        string name,
        int weeks,
        IReadOnlyList<MesoDay> days) =>
        Serialize(writer =>
        {
            writer.WriteString("id", GymIds.Mesocycle(mesoId));

            // The partition key has to be on the document as well as on the
            // request — Cosmos rejects a write whose /objectId is missing
            // rather than inferring it from the PartitionKey passed alongside.
            writer.WriteString("objectId", objectId);
            writer.WriteString("type", GymIds.MesocycleType);
            writer.WriteString("name", name);
            writer.WriteNumber("weeks", weeks);

            // A new block holds nothing, and says so: written here, the
            // counters are right from the first session on, and the list never
            // has to count this block the way it counts one from before they
            // existed.
            writer.WriteNumber("sessionCount", 0);
            writer.WriteNumber("submittedCount", 0);
            writer.WriteBoolean("countsVerified", true);

            writer.WriteStartArray("days");

            foreach (var day in days)
            {
                writer.WriteStartObject();
                writer.WriteNumber("dayIndex", day.DayIndex);
                writer.WriteString("label", day.Label);
                WritePlan(writer, day.Plan);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        });

    /// <summary>
    /// A saved day plan. Four keys, and the plan array is the same shape a day
    /// on a mesocycle carries — deliberately, since applying one is a copy.
    /// </summary>
    private static MemoryStream SerializeTemplate(
        string objectId,
        string templateId,
        string name,
        IReadOnlyList<PlannedExercise> plan) =>
        Serialize(writer =>
        {
            // The prefix is already on it, unlike a mesocycle id: nothing
            // references a template, so there is only one form of the id.
            writer.WriteString("id", templateId);
            writer.WriteString("objectId", objectId);
            writer.WriteString("type", GymIds.TemplateType);
            writer.WriteString("name", name);
            WritePlan(writer, plan);
        });

    /// <summary>
    /// The preferences document: both lists, always present, so a patch of
    /// either one has a property to set, and the profile, the gyms and the
    /// swaps only when they say something — <see cref="ExercisePreferences.Read"/>
    /// reads an absent one as empty, and <c>PatchOperation.Set</c> creates the
    /// property the first time one is saved.
    /// </summary>
    private static MemoryStream SerializePreferences(string objectId, ExercisePreferences preferences) =>
        Serialize(writer =>
        {
            writer.WriteString("id", GymIds.Preferences(objectId));
            writer.WriteString("objectId", objectId);
            writer.WriteString("type", GymIds.PreferencesType);

            writer.WriteStartArray("favorites");

            foreach (var name in preferences.Favorites)
            {
                writer.WriteStringValue(name);
            }

            writer.WriteEndArray();
            writer.WriteStartArray("recent");

            foreach (var name in preferences.Recent)
            {
                writer.WriteStringValue(name);
            }

            writer.WriteEndArray();

            if (!preferences.Profile.IsEmpty)
            {
                writer.WritePropertyName("profile");
                writer.WriteStartObject();

                foreach (var (key, value) in ProfileValue(preferences.Profile))
                {
                    switch (value)
                    {
                        case string text:
                            writer.WriteString(key, text);
                            break;
                        case double number:
                            writer.WriteNumber(key, number);
                            break;
                    }
                }

                writer.WriteEndObject();
            }

            if (preferences.Gyms.Count > 0)
            {
                writer.WriteStartArray("gyms");

                foreach (var gym in preferences.Gyms)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", gym.Name);
                    WriteStrings(writer, "has", gym.Has);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (preferences.Swaps.Count > 0)
            {
                writer.WriteStartArray("swaps");

                foreach (var swap in preferences.Swaps)
                {
                    writer.WriteStartObject();
                    writer.WriteString("exerciseName", swap.ExerciseName);
                    WriteStrings(writer, "to", swap.To);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }
        });

    /// <summary>An array of strings under <paramref name="name"/>, written even when empty.</summary>
    private static void WriteStrings(Utf8JsonWriter writer, string name, IReadOnlyList<string> values)
    {
        writer.WriteStartArray(name);

        foreach (var value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    /// <summary>
    /// A profile as a patch value — a dictionary, for the reason
    /// <see cref="DayValues"/> gives, with unknown fields left off rather than
    /// written as null, the way <see cref="LifterProfile.Read"/> reads them.
    /// </summary>
    private static Dictionary<string, object> ProfileValue(LifterProfile profile)
    {
        var value = new Dictionary<string, object>();

        if (profile.Experience is not null)
        {
            value["experience"] = profile.Experience;
        }

        if (profile.BodyweightKg is not null)
        {
            value["bodyweightKg"] = profile.BodyweightKg.Value;
        }

        if (profile.Goal is not null)
        {
            value["goal"] = profile.Goal;
        }

        if (profile.Injuries is not null)
        {
            value["injuries"] = profile.Injuries;
        }

        return value;
    }

    /// <summary>
    /// A custom exercise. Optional fields are left off rather than written as
    /// null, which is how the shipped library spells "not known" and how
    /// <see cref="CustomExercise.Read"/> reads it back.
    /// </summary>
    private static MemoryStream SerializeExercise(string objectId, CustomExercise exercise) =>
        Serialize(writer =>
        {
            writer.WriteString("id", exercise.Id);
            writer.WriteString("objectId", objectId);
            writer.WriteString("type", GymIds.ExerciseType);
            writer.WriteString("name", exercise.Name);

            if (exercise.Equipment is not null)
            {
                writer.WriteString("equipment", exercise.Equipment);
            }

            if (exercise.Group is not null)
            {
                writer.WriteString("group", exercise.Group);
            }

            if (exercise.Muscles.Count > 0)
            {
                writer.WriteStartArray("muscles");

                foreach (var muscle in exercise.Muscles)
                {
                    writer.WriteStringValue(muscle);
                }

                writer.WriteEndArray();
            }

            if (exercise.VariationOf is not null)
            {
                writer.WriteString("variationOf", exercise.VariationOf);
            }

            if (exercise.Pattern is not null)
            {
                writer.WriteString("pattern", exercise.Pattern);
            }

            // Lists only when they hold something, as the muscles are: absent
            // is how the shipped library and CustomExercise.Read both spell
            // "not described".
            if (exercise.Needs is { Count: > 0 })
            {
                WriteStrings(writer, "needs", exercise.Needs);
            }

            if (exercise.Load is not null)
            {
                writer.WriteString("load", exercise.Load);
            }

            if (exercise.PerSide)
            {
                writer.WriteBoolean("perSide", true);
            }

            if (exercise.Alternatives is { Count: > 0 })
            {
                WriteStrings(writer, "alternatives", exercise.Alternatives);
            }

            if (exercise.Cues is { Count: > 0 })
            {
                WriteStrings(writer, "cues", exercise.Cues);
            }
        });

    /// <summary>
    /// A whole session, eight keys: what Start creates, with the day's plan as
    /// entries holding no sets, and what every read-then-replace above writes
    /// back. The hot-path patches append into the entries it leaves.
    /// </summary>
    private static MemoryStream SerializeSession(string objectId, GymSession session) =>
        Serialize(writer =>
        {
            writer.WriteString("id", session.Id);
            writer.WriteString("objectId", objectId);
            writer.WriteString("type", GymIds.SessionType);
            // All three or none — a freestanding session has no block, so no
            // cell in one. Left off rather than written as null, so the block
            // queries' `c.mesoId = @mesoId` cannot match one.
            if (session.MesoId is { } mesoId)
            {
                writer.WriteString("mesoId", mesoId);
                writer.WriteNumber("week", session.Week!.Value);
                writer.WriteNumber("dayIndex", session.DayIndex!.Value);
            }

            writer.WriteString("status", session.Status);

            writer.WriteStartArray("entries");

            foreach (var entry in session.Entries)
            {
                writer.WriteStartObject();
                writer.WriteString("exerciseName", entry.ExerciseName);

                // Only on an entry that was swapped, and it has to be written
                // here rather than only by the swap: every read-then-replace in
                // this file goes through this method, and a drag that dropped it
                // would quietly forget what the substitute is standing in for.
                if (entry.SwappedFrom is { } swappedFrom)
                {
                    writer.WriteString("swappedFrom", swappedFrom);
                }

                writer.WriteStartArray("sets");

                foreach (var set in entry.Sets)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("weightKg", set.WeightKg);
                    writer.WriteNumber("reps", set.Reps);

                    if (set.Rpe is { } rpe)
                    {
                        writer.WriteNumber("rpe", rpe);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        });

    /// <summary>
    /// One document, written by <paramref name="writeProperties"/> between its
    /// braces, as the rewound stream the stream APIs take.
    /// </summary>
    private static MemoryStream Serialize(Action<Utf8JsonWriter> writeProperties)
    {
        var payload = new MemoryStream();

        using (var writer = new Utf8JsonWriter(payload))
        {
            writer.WriteStartObject();
            writeProperties(writer);
            writer.WriteEndObject();
        }

        payload.Position = 0;
        return payload;
    }

    /// <summary>The <c>plan</c> array a day and a template both carry.</summary>
    private static void WritePlan(Utf8JsonWriter writer, IReadOnlyList<PlannedExercise> plan)
    {
        writer.WriteStartArray("plan");

        foreach (var exercise in plan)
        {
            writer.WriteStartObject();
            writer.WriteString("exerciseName", exercise.ExerciseName);
            writer.WriteNumber("sets", exercise.Sets);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    /// <summary>
    /// The days of a block as a patch value, shaped the way the Cosmos SDK
    /// will serialize them.
    ///
    /// Dictionaries rather than a record, and this is not a style choice: the
    /// value of a patch operation goes through the CosmosClient's own
    /// serializer, which is still Newtonsoft, so a record would arrive in the
    /// document with its C# property names — <c>DayIndex</c>, <c>Label</c> —
    /// and stop matching everything that reads it. A dictionary's keys are
    /// written literally, so what is spelled here is what is stored.
    ///
    /// <c>dayIndex</c> is written from the array position rather than copied
    /// off the MesoDay, so the stored index cannot disagree with where the day
    /// actually sits — the same reason the request reader refuses to accept one
    /// from the client.
    /// </summary>
    private static List<Dictionary<string, object?>> DayValues(IReadOnlyList<MesoDay> days) =>
        days
            .Select((day, index) => new Dictionary<string, object?>
            {
                ["dayIndex"] = index,
                ["label"] = day.Label,
                ["plan"] = PlanValue(day.Plan),
            })
            .ToList();

    /// <summary>
    /// A plan as a patch value — dictionaries, for the reason
    /// <see cref="DayValues"/> gives.
    /// </summary>
    private static List<Dictionary<string, object?>> PlanValue(IReadOnlyList<PlannedExercise> plan) =>
        plan
            .Select(exercise => new Dictionary<string, object?>
            {
                ["exerciseName"] = exercise.ExerciseName,
                ["sets"] = exercise.Sets,
            })
            .ToList();

    /// <summary>
    /// Turns a failed stream response into the exception the endpoints answer
    /// for. <see cref="GymEndpoint"/> is what turns it into words.
    /// </summary>
    private static CosmosException Failure(ResponseMessage response, string what) =>
        new(
            $"{what} {response.ErrorMessage}",
            response.StatusCode,
            subStatusCode: CosmosDiagnosticsHandler.SubStatus(response.Headers),
            activityId: response.Headers.ActivityId,
            requestCharge: response.Headers.RequestCharge);

    /// <summary>The same, for a transactional batch.</summary>
    private static CosmosException Failure(TransactionalBatchResponse response, string what) =>
        new(
            $"{what} {response.ErrorMessage}",
            response.StatusCode,
            subStatusCode: CosmosDiagnosticsHandler.SubStatus(response.Headers),
            activityId: response.ActivityId,
            requestCharge: response.RequestCharge);
}

/// <summary>
/// What a block delete removed, and where it left the user.
///
/// <c>NewCurrentMesoId</c> is null both when nothing was repointed — the
/// deleted block was not the current one — and when there is no block left to
/// point at. The endpoint tells those apart from <c>Found</c> and the request
/// itself; nothing downstream needs to.
/// </summary>
public readonly record struct MesocycleDeletion(
    bool Found,
    int SessionsDeleted,
    string? NewCurrentMesoId)
{
    public static MesocycleDeletion NotFound => new(false, 0, null);
}

/// <summary>
/// What Start did: the session to log into, and whether it was already open.
/// A null session means the date has as many sessions as it is allowed, or —
/// with <c>BlockMissing</c> — that there was no block left to file it under.
/// </summary>
public readonly record struct SessionCreation(GymSession? Session, bool Resumed, bool BlockMissing = false)
{
    /// <summary>
    /// The block the session was to be filed under was deleted between the
    /// endpoint reading it and the create. Nothing was written.
    /// </summary>
    public static SessionCreation NoBlock => new(null, Resumed: false, BlockMissing: true);
}

/// <summary>How a guarded patch ended.</summary>
public enum PatchResult
{
    /// <summary>The operation was applied. The ordinary answer.</summary>
    Applied,

    /// <summary>
    /// A retry of something that already landed. Success as far as the client
    /// is concerned — it means the first attempt got through and only the
    /// response was lost, which is the normal failure on a gym's wifi.
    /// </summary>
    AlreadyApplied,

    /// <summary>
    /// The session is not in the state the caller thought. Neither side is
    /// wrong exactly; the client's copy is stale and needs re-reading.
    /// </summary>
    Conflict,

    /// <summary>No session with that id in this user's partition.</summary>
    SessionNotFound,

    /// <summary>The session exists; that entry index does not.</summary>
    EntryNotFound,
}

/// <summary>
/// A guarded patch's result, with the count the session actually holds — which
/// is what a client needs to resync after a conflict, and what saves it a read
/// of its own.
/// </summary>
public readonly record struct PatchOutcome(PatchResult Result, int Actual)
{
    /// <summary>
    /// Applied carries no count: the caller told the server what the count was
    /// and the guard is what proved it, so the new one is that plus or minus
    /// the operation. Every other outcome carries the count the document
    /// actually holds, because in those the caller's number is the thing that
    /// was wrong.
    /// </summary>
    public static PatchOutcome Applied => new(PatchResult.Applied, 0);

    public static PatchOutcome SessionNotFound => new(PatchResult.SessionNotFound, 0);

    public static PatchOutcome AlreadyApplied(int actual) => new(PatchResult.AlreadyApplied, actual);

    public static PatchOutcome Conflict(int actual) => new(PatchResult.Conflict, actual);

    public static PatchOutcome EntryNotFound(int entryCount) =>
        new(PatchResult.EntryNotFound, entryCount);
}

/// <summary>How a drag on the entry list ended.</summary>
public enum ReorderResult
{
    /// <summary>The move was written. The ordinary answer.</summary>
    Applied,

    /// <summary>
    /// A retry of a move that already landed — the entry named in the request
    /// is already sitting at <c>to</c>. Success, the same as a hot-path
    /// <see cref="PatchResult.AlreadyApplied"/>.
    /// </summary>
    AlreadyApplied,

    /// <summary>
    /// The session does not match what the caller described — a different
    /// entry count, an index out of range, or the named exercise sitting
    /// somewhere the request did not expect. Nothing was written; re-read and
    /// try again.
    /// </summary>
    Conflict,

    /// <summary>No session with that id in this user's partition.</summary>
    SessionNotFound,
}

/// <summary>
/// A reorder's result, with the session as it now stands. <c>Session</c> is
/// null only for <see cref="ReorderResult.SessionNotFound"/> and for a
/// concurrent write the caller must re-read to see past.
/// </summary>
public readonly record struct ReorderOutcome(ReorderResult Result, GymSession? Session);

/// <summary>How taking an exercise out of a session ended.</summary>
public enum RemoveEntryResult
{
    /// <summary>The exercise was removed. The ordinary answer.</summary>
    Applied,

    /// <summary>
    /// A retry of a removal that already landed. Success, the same as a
    /// hot-path <see cref="PatchResult.AlreadyApplied"/>.
    /// </summary>
    AlreadyRemoved,

    /// <summary>
    /// The exercise still has sets logged against it. Not a stale client and
    /// not something a re-read fixes: this API does not delete a logged set as
    /// a side effect of anything, so the sets come off one at a time first.
    /// </summary>
    NotEmpty,

    /// <summary>
    /// The session does not match what the caller described — a different
    /// entry count, or another exercise sitting at that index. Nothing was
    /// written; re-read and decide again.
    /// </summary>
    Conflict,

    /// <summary>No session with that id in this user's partition.</summary>
    SessionNotFound,
}

/// <summary>
/// A removal's result, with the session as it now stands. <c>Session</c> is
/// null for <see cref="RemoveEntryResult.SessionNotFound"/> and for a
/// concurrent write the caller must re-read to see past.
/// </summary>
public readonly record struct RemoveEntryOutcome(RemoveEntryResult Result, GymSession? Session);

/// <summary>How swapping one exercise for another ended.</summary>
public enum SwapResult
{
    /// <summary>The swap was written. The ordinary answer.</summary>
    Applied,

    /// <summary>
    /// A retry of a swap that already landed. Success, the same as a hot-path
    /// <see cref="PatchResult.AlreadyApplied"/>.
    /// </summary>
    AlreadyApplied,

    /// <summary>
    /// The session does not match what the caller described — a different
    /// entry count, another exercise at that index, or a different number of
    /// sets on it. Nothing was written; re-read and swap again.
    /// </summary>
    Conflict,

    /// <summary>
    /// The swap would have inserted an entry into a session already at
    /// <see cref="GymLimits.MaxEntriesPerSession"/>. Not stale state, so a
    /// re-read does not fix it.
    /// </summary>
    SessionFull,

    /// <summary>No session with that id in this user's partition.</summary>
    SessionNotFound,
}

/// <summary>
/// A swap's result. <c>At</c> is where the substitute now sits and
/// <c>Replaced</c> whether it took the original's place or went in after it —
/// both meaningful only for the two success results. <c>Session</c> is null
/// for <see cref="SwapResult.SessionNotFound"/> and for a concurrent write the
/// caller must re-read to see past.
/// </summary>
public readonly record struct SwapOutcome(SwapResult Result, GymSession? Session, int At, bool Replaced)
{
    public static SwapOutcome SessionNotFound => new(SwapResult.SessionNotFound, null, 0, false);
}

/// <summary>How correcting a logged set ended.</summary>
public enum EditSetResult
{
    /// <summary>The set was rewritten. The ordinary answer.</summary>
    Applied,

    /// <summary>
    /// The set already holds these values — a retry of an edit that landed, or
    /// an edit that changed nothing. Success either way, and nothing was
    /// written.
    /// </summary>
    AlreadyApplied,

    /// <summary>
    /// Another exercise sits at that index, or it holds a different number of
    /// sets, so the set index may not mean the set the caller saw. Nothing was
    /// written; re-read and edit again.
    /// </summary>
    Conflict,

    /// <summary>No session with that id in this user's partition.</summary>
    SessionNotFound,
}

/// <summary>
/// An edit's result, with the session as it now stands. <c>Session</c> is null
/// for <see cref="EditSetResult.SessionNotFound"/> and for a concurrent write
/// the caller must re-read to see past.
/// </summary>
public readonly record struct EditSetOutcome(EditSetResult Result, GymSession? Session);

/// <summary>
/// What <see cref="GymStore.CreateExerciseAsync"/> did: wrote it, found one
/// with that name already, or found the account at its cap.
/// </summary>
public enum ExerciseCreation
{
    Created,
    Exists,
    Limit,
}
