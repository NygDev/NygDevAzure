using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.Cosmos;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace ApiFunctionApp.Gym;

/// <summary>
/// Workouts: starting one, reading one, listing them, submitting and deleting.
///
/// The per-tap logging is next door in <see cref="GymSets"/>, which is the hot
/// path and is shaped by that. Everything here happens once or twice a session
/// at most, so these are allowed to make two or three reads where that buys a
/// better answer.
/// </summary>
public class GymWorkouts(GymStore store, ILogger<GymWorkouts> logger)
{
    /// <summary>
    /// Start: opens today's draft, or hands back the one already open.
    ///
    /// The body is <c>{date, week, dayIndex}</c> and the mesocycle is not in it
    /// — the server reads the user's own pointer, which is a point read it
    /// wants anyway to check the week and the day against the block's shape.
    ///
    /// The date is the client's to send and cannot be derived here. This app
    /// runs in UTC, and a 21:00 session in Oslo is already tomorrow in UTC for
    /// half the year; deriving it would file evening workouts under the wrong
    /// day, and the day is the session's identity.
    ///
    /// 200 rather than 201 means the session was already open and is being
    /// resumed, which is the answer to Start tapped twice or to an app coming
    /// back from the background. Both carry the whole session, so a client that
    /// does not care about the difference can ignore it.
    /// </summary>
    [Function("GymWorkoutStart")]
    public Task<IActionResult> Start(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "gym/workouts")] HttpRequest request,
        CancellationToken cancellationToken) =>
        GymEndpoint.RunAsync(request, logger, cancellationToken, (objectId, token) =>
            GymEndpoint.WithBodyAsync(request, token, async body =>
            {
                if (!GymRequests.TryReadWorkoutStart(
                        body,
                        out var date,
                        out var freestanding,
                        out var requestedWeek,
                        out var requestedDay,
                        out var exercises,
                        out var error))
                {
                    return GymEndpoint.Invalid(error);
                }

                if (freestanding)
                {
                    return await StartFreestandingAsync(objectId, date, exercises, token);
                }

                var week = requestedWeek!.Value;
                var dayIndex = requestedDay!.Value;
                var mesoId = await store.ReadCurrentMesoIdAsync(objectId, token);

                if (mesoId is null)
                {
                    return GymEndpoint.Failure(
                        HttpStatusCode.Conflict,
                        "no_current_mesocycle",
                        "There is no block to log this against. Plan one first with "
                        + "POST /api/gym/mesocycles — that call also makes it the current block.");
                }

                var meso = await store.ReadMesocycleAsync(objectId, mesoId, token);

                if (meso is null)
                {
                    return GymEndpoint.Failure(
                        HttpStatusCode.InternalServerError,
                        "dangling_mesocycle",
                        $"The user is current on mesocycle {mesoId}, and there is no such document "
                        + "in db/gym.");
                }

                // The shape check happened in the reader; this is the check
                // against the block the user actually planned, which is the
                // only place that knows how long it is.
                if (week > meso.Weeks)
                {
                    return GymEndpoint.Invalid(
                        $"'week' is {week}, and '{meso.Name}' is {meso.Weeks} weeks long.");
                }

                if (dayIndex >= meso.Days.Count)
                {
                    return GymEndpoint.Invalid(
                        $"'dayIndex' is {dayIndex}, and '{meso.Name}' has {meso.Days.Count} days a week.");
                }

                // The day's plan becomes the session's opening entries, with
                // no sets against them. Seeding here rather than making the
                // client post an entry per planned exercise keeps Start one
                // round trip, and keeps the entry indexes the client logs
                // against consistent with what it was just handed.
                //
                // The targets themselves are not copied onto the session. They
                // live on the block, which the client already holds, so copying
                // them would be a second place for a number to be wrong after
                // the plan is edited.
                var seed = meso.Days[dayIndex].Plan
                    .Select(planned => new SessionEntry(planned.ExerciseName, []))
                    .ToArray();

                var creation = await store.CreateSessionAsync(
                    objectId,
                    date,
                    mesoId,
                    week,
                    dayIndex,
                    seed,
                    token);

                if (creation.BlockMissing)
                {
                    return GymEndpoint.Failure(
                        HttpStatusCode.Conflict,
                        "mesocycle_deleted",
                        $"Mesocycle {mesoId} was deleted while this workout was being started, so "
                        + "nothing was written. Read the current block again with "
                        + "GET /api/gym/mesocycles/current before starting another.");
                }

                if (creation.Session is not { } session)
                {
                    return DateFull(date);
                }

                logger.LogInformation(
                    "{Verb} session {SessionId} on week {Week} day {DayIndex} of {MesoId}.",
                    creation.Resumed ? "Resumed" : "Started",
                    session.Id,
                    week,
                    dayIndex,
                    mesoId);

                return Started(creation, session);
            }));

    /// <summary>
    /// Start, for a workout in no block.
    ///
    /// Everything the block's Start reads is absent here, which is the point of
    /// it: no pointer, so it works for someone who has never planned a block
    /// and works the same for someone who has; no week, so nothing ramps and
    /// nothing deloads; no day, so no plan to seed from. What opens it is the
    /// exercises the client sent, if any — a template it already holds — with
    /// no sets against them, exactly as a planned day's are.
    ///
    /// A freestanding session submitted later plans nothing, because there is
    /// no day to plan; it still counts toward recently used, because the
    /// picker does not care where an exercise was lifted.
    /// </summary>
    private async Task<IActionResult> StartFreestandingAsync(
        string objectId,
        DateOnly date,
        IReadOnlyList<string> exercises,
        CancellationToken cancellationToken)
    {
        var seed = exercises.Select(name => new SessionEntry(name, [])).ToArray();

        var creation = await store.CreateSessionAsync(
            objectId,
            date,
            mesoId: null,
            week: null,
            dayIndex: null,
            seed,
            cancellationToken);

        if (creation.Session is not { } session)
        {
            return DateFull(date);
        }

        logger.LogInformation(
            "{Verb} freestanding session {SessionId}.",
            creation.Resumed ? "Resumed" : "Started",
            session.Id);

        return Started(creation, session);
    }

    /// <summary>
    /// 201 for a new draft, 200 for one that was already open — see
    /// <see cref="Start"/>.
    /// </summary>
    private static ObjectResult Started(SessionCreation creation, GymSession session) =>
        new(new
        {
            ok = true,
            resumed = creation.Resumed,
            workout = session.ToResponse(),
        })
        {
            StatusCode = (int)(creation.Resumed ? HttpStatusCode.OK : HttpStatusCode.Created),
        };

    private static IActionResult DateFull(DateOnly date) => GymEndpoint.Failure(
        HttpStatusCode.Conflict,
        "date_full",
        $"There are already as many sessions filed under {date:yyyy-MM-dd} as this API "
        + "will suffix. A second workout in a day is ordinary and gets its own id; ten "
        + "is a client that has lost the id it was handed. Read the day back with "
        + "GET /api/gym/workouts before starting another.");

    /// <summary>
    /// One workout in full — entries, sets and derived totals.
    ///
    /// The workout detail screen, and the way a client resyncs after a
    /// conflict. It is also how a draft is resumed without going through Start:
    /// the id is <c>session_</c> plus today's date, so a client can build it
    /// and ask for it directly, with no "which block, which cell was I on"
    /// lookup in front of it.
    /// </summary>
    [Function("GymWorkoutRead")]
    public Task<IActionResult> Read(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "gym/workouts/{sessionId}")] HttpRequest request,
        string sessionId,
        CancellationToken cancellationToken) =>
        GymEndpoint.RunAsync(request, logger, cancellationToken, async (objectId, token) =>
        {
            if (!GymIds.IsSessionId(sessionId))
            {
                return GymEndpoint.Invalid(SessionIdHelp(sessionId));
            }

            var session = await store.ReadSessionAsync(objectId, sessionId, token);

            return session is null
                ? NoSuchSession(sessionId)
                : new OkObjectResult(new { ok = true, workout = session.ToResponse() });
        });

    /// <summary>
    /// Every session in a block, newest first — History, and the block map's
    /// per-cell status.
    ///
    /// <c>?mesoId=</c> picks the block; without it the current one is used, so
    /// the common call needs nothing but the route. Sessions come back with
    /// their totals already added up, because volume and average RPE are
    /// derived rather than stored and the entries had to be read to derive
    /// them.
    ///
    /// <c>?include=entries</c> keeps those entries on the answer instead of
    /// dropping them once they are added up. It exists for one caller — the
    /// planner's Analytics view, which charts one lift across a block and
    /// therefore needs to know which exercise each session's volume came from,
    /// which no total carries. Without it that view opens every session in the
    /// block one at a time: up to forty-eight round trips, and forty-eight
    /// point reads, for sets this query had already read and this endpoint had
    /// already parsed.
    ///
    /// So it is opt-in rather than the default, and the asymmetry is the point:
    /// answering with the sets costs the bytes and nothing else, while asking
    /// for them when the block map is all that is wanted would put a session
    /// document per cell on the wire for a screen that draws a tick per cell.
    /// </summary>
    [Function("GymWorkoutList")]
    public Task<IActionResult> List(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "gym/workouts")] HttpRequest request,
        CancellationToken cancellationToken) =>
        GymEndpoint.RunAsync(request, logger, cancellationToken, async (objectId, token) =>
        {
            var requested = request.Query["mesoId"].FirstOrDefault();

            if (requested is not null && !GymIds.IsWellFormed(requested))
            {
                return GymEndpoint.Invalid($"'{requested}' is not a mesocycle id.");
            }

            // Named rather than boolean — `?include=` is the shape that has
            // somewhere to grow — and spelled exactly. A misspelling that
            // quietly answered without the sets would read on the client as a
            // block in which nobody has ever lifted anything.
            var include = request.Query["include"].FirstOrDefault();

            if (include is not null && include != "entries")
            {
                return GymEndpoint.Invalid(
                    $"'include' is '{include}', and the only thing this route can include is "
                    + "'entries'. Leave it off for the totals alone.");
            }

            var from = request.Query["from"].FirstOrDefault();
            var to = request.Query["to"].FirstOrDefault();

            if (from is not null || to is not null)
            {
                return await ListBetweenAsync(objectId, requested, from, to, include == "entries", token);
            }

            var mesoId = requested ?? await store.ReadCurrentMesoIdAsync(objectId, token);

            if (mesoId is null)
            {
                return new OkObjectResult(new
                {
                    ok = true,
                    mesoId = (string?)null,
                    sessions = Array.Empty<object>(),
                });
            }

            var sessions = await store.ListSessionsAsync(
                objectId,
                mesoId,
                token,
                withEntries: include == "entries");

            return new OkObjectResult(new
            {
                ok = true,
                mesoId,
                sessions = sessions.Select(session => session.ToResponse()).ToArray(),
            });
        });

    /// <summary>
    /// The longest range <c>?from=&amp;to=</c> may span, both days included.
    ///
    /// A year is what History scrolls back through at most in one read, and the
    /// bound is what keeps the answer one page of small documents — two hundred
    /// workouts in a year is a lot of training and around 400 KB of sets, which
    /// is already more than a phone wants with <c>include=entries</c>.
    /// </summary>
    private const int MaxRangeDays = 366;

    /// <summary>
    /// <c>GET /gym/workouts?from=&amp;to=</c>: every session logged in a date
    /// range, newest first — freestanding ones and those in any block, side by
    /// side, each naming its block when it has one.
    ///
    /// It is History for a lifter who does not train in blocks, and the reason
    /// it is a date range rather than "the freestanding ones": the block list
    /// can only find sessions by their block, so without this a freestanding
    /// session would be reachable only by guessing its id. Someone who used to
    /// run blocks and stopped gets one history rather than two.
    ///
    /// Both ends are required and are the phone's local dates, the same as
    /// Start's. <c>mesoId</c> alongside them is refused rather than combined: a
    /// client that wants one block's sessions has the route for that.
    /// </summary>
    private async Task<IActionResult> ListBetweenAsync(
        string objectId,
        string? mesoId,
        string? fromText,
        string? toText,
        bool withEntries,
        CancellationToken cancellationToken)
    {
        if (mesoId is not null)
        {
            return GymEndpoint.Invalid(
                "'mesoId' and a date range are two different lists. Send 'mesoId' for one block's "
                + "sessions, or 'from' and 'to' for every session in that range, block or not.");
        }

        if (!TryReadRangeDate("from", fromText, out var from, out var error)
            || !TryReadRangeDate("to", toText, out var to, out error))
        {
            return GymEndpoint.Invalid(error);
        }

        if (to < from)
        {
            return GymEndpoint.Invalid($"'to' is {to:yyyy-MM-dd}, before 'from' at {from:yyyy-MM-dd}.");
        }

        if (to.DayNumber - from.DayNumber + 1 > MaxRangeDays)
        {
            return GymEndpoint.Invalid(
                $"{from:yyyy-MM-dd} to {to:yyyy-MM-dd} is {to.DayNumber - from.DayNumber + 1} days, over "
                + $"the {MaxRangeDays} one read covers. Ask for it a year at a time.");
        }

        var sessions = await store.ListSessionsBetweenAsync(objectId, from, to, cancellationToken, withEntries);

        return new OkObjectResult(new
        {
            ok = true,
            from = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            to = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            sessions = sessions.Select(session => session.ToResponse()).ToArray(),
        });
    }

    private static bool TryReadRangeDate(string name, string? value, out DateOnly date, out string error)
    {
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(value))
        {
            date = default;
            error = $"'{name}' is missing. A date range needs both 'from' and 'to', as YYYY-MM-DD in "
                + "the phone's own timezone, the same date Start files a workout under.";
            return false;
        }

        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            error = $"'{name}' is '{value}', which is not YYYY-MM-DD.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Finish and submit: the status set, and the block's submitted count with
    /// it — and, for a day that plans nothing, the workout that was just
    /// finished becoming its plan.
    ///
    /// The submit itself is one idempotent transaction: the session and its
    /// block's counter together, guarded so a resend counts nothing twice — see
    /// <see cref="GymStore.SubmitAsync"/>. What follows it is a separate
    /// decision about the plan, and it is deliberately downstream of the write
    /// that matters: the session is submitted before any of it runs, and
    /// nothing it finds can un-submit it.
    ///
    /// <c>planned</c> in the response says whether the day was written. It is
    /// false on almost every submit — the day was already planned, by hand or
    /// by the first session logged against it — and a client that reloads the
    /// block after submitting does not need to read it at all.
    /// </summary>
    [Function("GymWorkoutSubmit")]
    public Task<IActionResult> Submit(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "gym/workouts/{sessionId}/submit")] HttpRequest request,
        string sessionId,
        CancellationToken cancellationToken) =>
        GymEndpoint.RunAsync(request, logger, cancellationToken, async (objectId, token) =>
        {
            if (!GymIds.IsSessionId(sessionId))
            {
                return GymEndpoint.Invalid(SessionIdHelp(sessionId));
            }

            var session = await store.SubmitAsync(objectId, sessionId, token);

            if (session is null)
            {
                return NoSuchSession(sessionId);
            }

            logger.LogInformation("Submitted session {SessionId}.", sessionId);

            // Side by side rather than one after the other. Neither reads what
            // the other writes — one is the block document, the other the
            // preferences document — and each is a read and maybe a write, so
            // in sequence they were up to four round trips on the one call a
            // finished workout waits on. Neither throws past its own catch.
            var planning = PlanDayAsync(objectId, session, token);
            var recording = RecordRecentAsync(objectId, session, token);

            await Task.WhenAll(planning, recording);

            var planned = await planning;

            return new OkObjectResult(new
            {
                ok = true,
                id = sessionId,
                status = GymSession.Submitted,
                planned,
            });
        });

    /// <summary>
    /// <see cref="PlanFromFirstWorkoutAsync"/>, with a failure logged and
    /// answered as "not planned".
    /// </summary>
    private async Task<bool> PlanDayAsync(string objectId, GymSession session, CancellationToken cancellationToken)
    {
        try
        {
            return await PlanFromFirstWorkoutAsync(objectId, session, cancellationToken);
        }
        // The same two as recording below: Cosmos refusing, or a block
        // document this code cannot read (see GymDocument). The second one is
        // the one that matters most here — it is not retryable, so letting it
        // through as a 500 would fail every resend of a submit that has
        // already landed, and the workout could never be finished on screen.
        catch (Exception ex) when (ex is CosmosException or InvalidOperationException)
        {
            // The workout is submitted; this is the part nobody asked for.
            // Answering 502 here would tell a client its session failed to
            // submit when it did not, and the day is still plannable by
            // hand or by the next workout logged against it.
            logger.LogWarning(
                ex,
                "Planning the day from session {SessionId} failed after it was submitted.",
                session.Id);

            return false;
        }
    }

    /// <summary>
    /// Puts what this workout lifted at the front of the recently used list.
    ///
    /// Here rather than on the set-tap, deliberately: a set is the one hot path
    /// in this API and stays a single patch with nothing in front of it. Submit
    /// happens once a workout, and "recent" only needs to be as fresh as the
    /// last finished one. An exercise added and never lifted is not recent.
    ///
    /// Downstream of the submit and unable to undo it, like planning the day:
    /// a failure is logged and the workout still answers submitted. Resubmitting
    /// a session — correcting one from History ends without a submit, so this is
    /// a retry — records it again, which leaves the list as it was.
    /// </summary>
    private async Task RecordRecentAsync(string objectId, GymSession session, CancellationToken cancellationToken)
    {
        var lifted = session.Entries
            .Where(entry => entry.Sets.Count > 0)
            .Select(entry => entry.ExerciseName)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        try
        {
            await store.RecordRecentAsync(objectId, lifted, cancellationToken);
        }
        catch (Exception ex) when (ex is CosmosException or InvalidOperationException)
        {
            logger.LogWarning(
                ex,
                "Recording session {SessionId}'s exercises as recently used failed after it was submitted.",
                session.Id);
        }
    }

    /// <summary>
    /// Plans an unplanned day from the workout just logged against it.
    ///
    /// A block can be created without planning a thing — the Plan tab asks for
    /// a name, a length and some day labels, and days are free to be filled in
    /// by training them. But every later week of an unplanned day pays for it:
    /// Start seeds nothing, the logging screen has no target set count to show
    /// against anything, and the same exercises are picked from the library
    /// again from scratch. So the first workout on such a day becomes what it
    /// prescribes, and week two opens with week one's exercises already in it.
    ///
    /// Only an <em>empty</em> day is written, and only from what was actually
    /// lifted. That is the whole rule: this never edits a plan, never touches a
    /// day someone typed, and has nothing to say about a block that was planned
    /// properly in the first place.
    ///
    /// One read and at most one write, both after the submit has already
    /// landed — the session itself is the one the submit's patch echoed back.
    /// The plan is read from the block rather than trusted from the patch's
    /// filter alone so the ordinary case — a planned day, every submit after
    /// the first — costs a point read and no write at all.
    /// </summary>
    private async Task<bool> PlanFromFirstWorkoutAsync(
        string objectId,
        GymSession session,
        CancellationToken cancellationToken)
    {
        // In no block, so there is no day to plan.
        if (session.MesoId is not { } mesoId || session.DayIndex is not { } dayIndex)
        {
            return false;
        }

        var plan = session.AsPlan();

        if (plan.Count == 0)
        {
            // Submitted with nothing logged in it. There is no workout here to
            // plan a day from, and an empty plan is what the day already has.
            return false;
        }

        var meso = await store.ReadMesocycleAsync(objectId, mesoId, cancellationToken);

        // A block deleted under a session that was still open, or a day the
        // block no longer has — editing a block does not move the sessions
        // logged in it, so a session can outlive its own cell. Neither is worth
        // an error on a submit that has already succeeded.
        if (meso is null || dayIndex >= meso.Days.Count)
        {
            return false;
        }

        if (meso.Days[dayIndex].Plan.Count > 0)
        {
            return false;
        }

        var planned = await store.CaptureDayPlanAsync(
            objectId,
            mesoId,
            dayIndex,
            plan,
            cancellationToken);

        if (planned)
        {
            logger.LogInformation(
                "Planned day {DayIndex} of {MesoId} from session {SessionId}: {Count} exercises.",
                dayIndex,
                mesoId,
                session.Id,
                plan.Count);
        }

        return planned;
    }

    /// <summary>
    /// Removes a workout.
    ///
    /// This exists because of a deliberate trade in the data model. Sessions are
    /// keyed on the date rather than on the cell of the block, so a cell can
    /// collect two workouts logged on different days — the rule that re-logging
    /// a day overwrites it was relaxed, on the grounds that silently destroying
    /// a logged workout because the wrong day was tapped is worse than a
    /// duplicate you can see. Seeing it is only half an answer without this.
    /// </summary>
    [Function("GymWorkoutDelete")]
    public Task<IActionResult> Delete(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "gym/workouts/{sessionId}")] HttpRequest request,
        string sessionId,
        CancellationToken cancellationToken) =>
        GymEndpoint.RunAsync(request, logger, cancellationToken, async (objectId, token) =>
        {
            if (!GymIds.IsSessionId(sessionId))
            {
                return GymEndpoint.Invalid(SessionIdHelp(sessionId));
            }

            if (!await store.DeleteSessionAsync(objectId, sessionId, token))
            {
                return NoSuchSession(sessionId);
            }

            logger.LogInformation("Deleted session {SessionId}.", sessionId);

            return new OkObjectResult(new { ok = true, id = sessionId, deleted = true });
        });

    /// <summary>
    /// The 404 every workout route shares — worth one shape, because the id is
    /// constructible and a client asking for one that is not there is usually a
    /// client that built it slightly wrong.
    /// </summary>
    internal static IActionResult NoSuchSession(string sessionId) => GymEndpoint.Failure(
        HttpStatusCode.NotFound,
        "no_such_workout",
        $"There is no workout {sessionId} in this user's training log. Session ids are "
        + "'session_' and the date it was logged on, so a draft for today can be asked for directly "
        + "— but only after Start has created it.");

    private static string SessionIdHelp(string sessionId) =>
        $"'{sessionId}' is not a workout id. They look like session_2026-09-03, or "
        + "session_2026-09-03_2 for a second workout on the same day.";
}
