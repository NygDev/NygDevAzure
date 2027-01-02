using System.Globalization;
using System.Text.Json;

namespace ApiFunctionApp.Gym;

/// <summary>
/// The bodies the front end posts, and what makes each of them acceptable.
///
/// Validation here is stricter than the storage strictly needs, and the reason
/// is that Cosmos will store anything: a weight of 1e9 kilograms or a
/// <c>dayIndex</c> of 400 costs the same RU as a real one and is only
/// discovered later, on a screen that cannot render it. Everything refused
/// below is refused with the value and the bound in the message, because these
/// are read by whoever is holding a request that is not working.
///
/// What is deliberately <em>not</em> validated is anything the design leaves to
/// the user: exercise names are free text because custom exercises are the
/// point, and a weight is not required to land on a 2.5 kg step because plates
/// and machines do not agree about that.
/// </summary>
internal static class GymRequests
{
    /// <summary>
    /// <c>POST /api/gym/mesocycles</c> — the Plan tab creating a block.
    /// </summary>
    public static bool TryReadMesocycle(
        JsonElement body,
        out string name,
        out int weeks,
        out IReadOnlyList<MesoDay> days,
        out string error)
    {
        name = string.Empty;
        weeks = 0;
        days = [];

        return GymJson.TryReadString(body, "name", GymLimits.MaxNameLength, out name, out error)
            && GymJson.TryReadInt(body, "weeks", GymLimits.MinWeeks, GymLimits.MaxWeeks, out weeks, out error)
            && TryReadDays(body, out days, out error);
    }

    /// <summary>
    /// The optional <c>id</c> on the two creates whose documents have no
    /// natural key, a block and a day template. Sending one is what makes the
    /// create safe to resend; see <see cref="GymIds.IsNewUlid"/>.
    /// </summary>
    public static bool TryReadNewId(
        JsonElement body,
        Func<string, bool> isNewId,
        string shape,
        out string? id,
        out string error)
    {
        if (!GymJson.TryReadOptionalString(body, "id", GymLimits.MaxTagLength, out id, out error))
        {
            return false;
        }

        if (id is not null && !isNewId(id))
        {
            error = $"'id' is '{id}', expected {shape} made within the last day. It is there so a "
                + "create can be sent again without making a second copy; leave it out and the API "
                + "makes one.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// <c>PATCH /api/gym/mesocycles/{id}</c> — the Plan tab editing one.
    ///
    /// Every field is optional and an absent one is left alone, which is what
    /// makes renaming a day and changing the block length two independent calls
    /// rather than a read-modify-write the client has to get right. Sending
    /// none of them is not an error: it is a no-op, and answering 400 for it
    /// would make an idempotent save awkward for no gain.
    /// </summary>
    public static bool TryReadMesocyclePatch(
        JsonElement body,
        out string? name,
        out int? weeks,
        out IReadOnlyList<MesoDay>? days,
        out string error)
    {
        name = null;
        weeks = null;
        days = null;
        error = string.Empty;

        if (body.TryGetProperty("name", out _))
        {
            if (!GymJson.TryReadString(body, "name", GymLimits.MaxNameLength, out var readName, out error))
            {
                return false;
            }

            name = readName;
        }

        if (body.TryGetProperty("weeks", out _))
        {
            if (!GymJson.TryReadInt(
                    body,
                    "weeks",
                    GymLimits.MinWeeks,
                    GymLimits.MaxWeeks,
                    out var readWeeks,
                    out error))
            {
                return false;
            }

            weeks = readWeeks;
        }

        if (body.TryGetProperty("days", out _))
        {
            if (!TryReadDays(body, out var readDays, out error))
            {
                return false;
            }

            days = readDays;
        }

        return true;
    }

    /// <summary>
    /// <c>PUT /api/gym/mesocycles/current</c> — the Plan tab switching blocks.
    ///
    /// The id goes in the body rather than in the route because the route is
    /// the thing being set: <c>gym/mesocycles/current</c> is the pointer, and
    /// PUT replaces what it names. It also keeps the literal segment from
    /// competing with <c>gym/mesocycles/{mesoId}</c> for the same verb.
    /// </summary>
    public static bool TryReadCurrentMesocycle(
        JsonElement body,
        out string mesoId,
        out string error)
    {
        // 255 is the id ceiling Cosmos itself imposes, and the same bound
        // GymIds.IsWellFormed checks below. Anything this long is not an id
        // this API handed out, but rejecting it for length says so more
        // usefully than rejecting it for shape.
        if (!GymJson.TryReadString(body, "mesoId", 255, out mesoId, out error))
        {
            return false;
        }

        if (!GymIds.IsWellFormed(mesoId))
        {
            error = $"'{mesoId}' is not a mesocycle id. They are the ids this API hands back from "
                + "POST /api/gym/mesocycles and GET /api/gym/mesocycles, not names.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// <c>POST /api/gym/templates</c> and <c>PUT /api/gym/templates/{id}</c> —
    /// saving a day plan to reuse, and re-saving one.
    ///
    /// One body for both, because a template is two fields and re-saving
    /// replaces both of them. There is no partial edit here the way there is on
    /// a mesocycle: the Plan tab holds the whole template while it is being
    /// worked on and sends back what it is holding, so an optional-field patch
    /// would only be a second way to send the same thing.
    ///
    /// An empty <c>plan</c> is refused, unlike a day's. A day with nothing
    /// planned is the ordinary starting state — you name it before you fill it
    /// — but a template <em>is</em> the exercises it drops into a day, so an
    /// empty one is a name that does nothing, and it would sit in the picker
    /// forever offering to clear a day.
    /// </summary>
    public static bool TryReadTemplate(
        JsonElement body,
        out string name,
        out IReadOnlyList<PlannedExercise> plan,
        out string error)
    {
        name = string.Empty;
        plan = [];

        if (!GymJson.TryReadString(body, "name", GymLimits.MaxNameLength, out name, out error)
            || !TryReadPlan(body, "The template's plan", out plan, out error))
        {
            return false;
        }

        if (plan.Count == 0)
        {
            error = "'plan' is missing or empty. A template is the exercises it drops into a day, "
                + "so plan the day first and save that — there is nothing to store otherwise.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// <c>POST /api/gym/exercises</c> and <c>PUT /api/gym/exercises/{id}</c> —
    /// describing an exercise of your own, and re-describing it.
    ///
    /// One body for both, and the whole record each time, as a template is: the
    /// screen that edits one holds all of it. <c>name</c> is in the PUT body too
    /// even though it cannot change — the endpoint checks it against the id, so
    /// a client that thinks it is renaming is told so rather than having the
    /// new name silently ignored.
    ///
    /// Every field but the name is optional. The vocabularies — the eight
    /// groups, the fifteen muscles, the equipment list, the kit, the movement
    /// patterns — are the shipped library's and are not checked here: this API
    /// has never read the library, and a value outside them is a description
    /// that matches nothing, which is the library's own rule for a misspelled
    /// muscle. The client offers them as choices rather than a text field.
    ///
    /// <c>load</c> is the exception, checked against
    /// <see cref="CustomExercise.Loads"/>: it decides what every weight logged
    /// on the exercise means, so a misspelling that quietly read as the
    /// equipment's default would misstate a whole history.
    /// </summary>
    public static bool TryReadExercise(
        JsonElement body,
        out CustomExercise exercise,
        out string error)
    {
        exercise = null!;

        if (!GymJson.TryReadString(body, "name", GymLimits.MaxExerciseNameLength, out var name, out error)
            || !GymJson.TryReadOptionalString(body, "equipment", GymLimits.MaxTagLength, out var equipment, out error)
            || !GymJson.TryReadOptionalString(body, "group", GymLimits.MaxTagLength, out var group, out error)
            || !GymJson.TryReadOptionalString(
                body,
                "variationOf",
                GymLimits.MaxExerciseNameLength,
                out var variationOf,
                out error)
            || !GymJson.TryReadStringList(
                body,
                "muscles",
                GymLimits.MaxMusclesPerExercise,
                GymLimits.MaxTagLength,
                out var muscles,
                out error,
                whyShort: "what it is for, main one first, not everything that works during it.")
            || !GymJson.TryReadOptionalString(body, "pattern", GymLimits.MaxTagLength, out var pattern, out error)
            || !GymJson.TryReadStringList(
                body,
                "needs",
                GymLimits.MaxNeedsPerExercise,
                GymLimits.MaxTagLength,
                out var needs,
                out error,
                whyShort: "everything it takes, not every piece of kit in the gym.")
            || !GymJson.TryReadOptionalString(body, "load", GymLimits.MaxTagLength, out var load, out error)
            || !GymJson.TryReadOptionalBool(body, "perSide", out var perSide, out error)
            || !GymJson.TryReadStringList(
                body,
                "alternatives",
                GymLimits.MaxAlternativesPerExercise,
                GymLimits.MaxExerciseNameLength,
                out var alternatives,
                out error,
                whyShort: "the best few stand-ins, best first, not everything that would do.")
            || !GymJson.TryReadStringList(
                body,
                "cues",
                GymLimits.MaxCuesPerExercise,
                GymLimits.MaxCueLength,
                out var cues,
                out error,
                whyShort: "a few things to think about mid-set, not a manual."))
        {
            return false;
        }

        // A family is one level deep and has a root. An exercise that is a
        // variation of itself is neither, and the swap sheet would offer it as
        // its own alternative.
        if (variationOf is not null && string.Equals(variationOf, name, StringComparison.OrdinalIgnoreCase))
        {
            error = $"'variationOf' is '{variationOf}', which is this exercise. Name the movement it "
                + "is a variation of — the regular one — or leave it out.";
            return false;
        }

        // The same, one tier along: an exercise cannot stand in for itself.
        if (alternatives.FirstOrDefault(other => string.Equals(other, name, StringComparison.OrdinalIgnoreCase))
            is { } itself)
        {
            error = $"'alternatives' names '{itself}', which is this exercise. Name what to do "
                + "instead of it when it is taken.";
            return false;
        }

        if (load is not null && !CustomExercise.Loads.Contains(load, StringComparer.Ordinal))
        {
            error = $"'load' is '{load}', expected one of {string.Join(", ", CustomExercise.Loads)}, "
                + "or null for the equipment's usual.";
            return false;
        }

        exercise = new CustomExercise(
            GymIds.Exercise(name),
            name,
            equipment,
            group,
            muscles,
            variationOf,
            pattern,
            needs,
            load,
            perSide,
            alternatives,
            cues);
        return true;
    }

    /// <summary>
    /// <c>PUT /api/gym/gyms</c> — the gyms the user trains at, whole.
    ///
    /// Whole for the reason favourites are: the screen that edits them holds
    /// the list, the request is its own retry, and two devices editing at once
    /// is a preference to tick again rather than anything logged. The field is
    /// required, so a malformed body cannot clear every gym.
    ///
    /// Each gym is a name and the kit it has. The name is unique ignoring case,
    /// because it is what the phone remembers as the gym you are standing in;
    /// the kit words are not checked against the library, for the reason
    /// muscles are not. An empty list is a gym with nothing in it — a park —
    /// and is allowed: it is somewhere only bodyweight work can be done.
    /// </summary>
    public static bool TryReadGyms(
        JsonElement body,
        out IReadOnlyList<SavedGym> gyms,
        out string error)
    {
        gyms = [];

        if (!body.TryGetProperty("gyms", out var property) || property.ValueKind != JsonValueKind.Array)
        {
            error = "'gyms' is missing or is not an array. Send the whole list, [] to clear it.";
            return false;
        }

        // Counted before anything in it is read, as TryReadStringList does and
        // for the same reason: the duplicate check below is quadratic.
        var count = property.GetArrayLength();

        if (count > GymLimits.MaxGyms)
        {
            error = $"'gyms' has {count} entries, over the {GymLimits.MaxGyms} allowed.";
            return false;
        }

        var read = new List<SavedGym>(count);

        foreach (var element in property.EnumerateArray())
        {
            var at = read.Count;

            if (element.ValueKind != JsonValueKind.Object)
            {
                error = $"gyms[{at}] is {element.ValueKind}, expected an object with 'name' and 'has'.";
                return false;
            }

            if (!GymJson.TryReadString(element, "name", GymLimits.MaxLabelLength, out var name, out error))
            {
                error = $"gyms[{at}]: {error}";
                return false;
            }

            if (!element.TryGetProperty("has", out var has) || has.ValueKind != JsonValueKind.Array)
            {
                error = $"gyms[{at}] ('{name}') has no 'has' array. Send the kit it has, [] for none.";
                return false;
            }

            if (!GymJson.TryReadStringList(
                    element,
                    "has",
                    GymLimits.MaxKitPerGym,
                    GymLimits.MaxTagLength,
                    out var kit,
                    out error,
                    whyShort: "a bound on a client sending every word it knows, not on any gym."))
            {
                error = $"gyms[{at}] ('{name}'): {error}";
                return false;
            }

            if (read.Any(gym => string.Equals(gym.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                error = $"'gyms' names '{name}' twice. A gym's name is how the phone remembers where "
                    + "you are, so two of them cannot share one, ignoring case.";
                return false;
            }

            read.Add(new SavedGym(name, kit));
        }

        gyms = read;
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// <c>PUT /api/gym/swaps</c> — the user's own swaps, whole: for each
    /// exercise that has some, what to go to when it is taken, best first.
    ///
    /// Whole, and required, for the reasons the gyms are. An exercise appears
    /// once, ignoring case; its list is one to
    /// <see cref="GymLimits.MaxSwapsPerExercise"/> names, none of them the
    /// exercise itself. An exercise with no swaps is left out rather than sent
    /// with an empty list, so an empty one is refused: it is a client that
    /// meant to remove the entry, or one that lost the names it meant to send.
    /// </summary>
    public static bool TryReadSwaps(
        JsonElement body,
        out IReadOnlyList<SwapPreference> swaps,
        out string error)
    {
        swaps = [];

        if (!body.TryGetProperty("swaps", out var property) || property.ValueKind != JsonValueKind.Array)
        {
            error = "'swaps' is missing or is not an array. Send the whole list, [] to clear it.";
            return false;
        }

        // Counted first, as the gyms are above.
        var count = property.GetArrayLength();

        if (count > GymLimits.MaxSwapLists)
        {
            error = $"'swaps' has {count} exercises, over the {GymLimits.MaxSwapLists} allowed.";
            return false;
        }

        var read = new List<SwapPreference>(count);

        foreach (var element in property.EnumerateArray())
        {
            var at = read.Count;

            if (element.ValueKind != JsonValueKind.Object)
            {
                error = $"swaps[{at}] is {element.ValueKind}, expected an object with 'exerciseName' and 'to'.";
                return false;
            }

            if (!GymJson.TryReadString(element, "exerciseName", GymLimits.MaxExerciseNameLength, out var name, out error))
            {
                error = $"swaps[{at}]: {error}";
                return false;
            }

            if (!GymJson.TryReadStringList(
                    element,
                    "to",
                    GymLimits.MaxSwapsPerExercise,
                    GymLimits.MaxExerciseNameLength,
                    out var to,
                    out error,
                    whyShort: "the few you go to first, not everything that would do."))
            {
                error = $"swaps[{at}] ('{name}'): {error}";
                return false;
            }

            if (to.Count == 0)
            {
                error = $"swaps[{at}] ('{name}') has no 'to'. An exercise with no swaps of your own is "
                    + "left out of the list rather than sent empty.";
                return false;
            }

            if (to.FirstOrDefault(other => string.Equals(other, name, StringComparison.OrdinalIgnoreCase))
                is { } itself)
            {
                error = $"swaps[{at}] swaps '{name}' for '{itself}', which is itself.";
                return false;
            }

            if (read.Any(swap => string.Equals(swap.ExerciseName, name, StringComparison.OrdinalIgnoreCase)))
            {
                error = $"'swaps' names '{name}' twice. Send one list per exercise.";
                return false;
            }

            read.Add(new SwapPreference(name, to));
        }

        swaps = read;
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// <c>PUT /api/gym/favorites</c> — the whole list of starred exercises.
    ///
    /// Whole rather than one star at a time, because a star toggled on one
    /// device and another toggled elsewhere is the only race here, and losing
    /// one of them is a preference to tap again rather than anything logged.
    /// The field is required, unlike an optional list elsewhere: an absent one
    /// reading as empty would make a malformed request clear every favourite.
    /// </summary>
    public static bool TryReadFavorites(
        JsonElement body,
        out IReadOnlyList<string> favorites,
        out string error)
    {
        favorites = [];

        if (!body.TryGetProperty("favorites", out var property) || property.ValueKind != JsonValueKind.Array)
        {
            error = "'favorites' is missing or is not an array. Send the whole list, [] to clear it.";
            return false;
        }

        return GymJson.TryReadStringList(
            body,
            "favorites",
            GymLimits.MaxFavorites,
            GymLimits.MaxExerciseNameLength,
            out favorites,
            out error);
    }

    /// <summary>
    /// <c>PUT /api/gym/profile</c> — the lifter's profile, whole.
    ///
    /// Every field is optional and the body replaces the profile entirely, so
    /// leaving a field off, sending null or sending blank all clear it. Whole
    /// rather than a patch for the reason favourites are: the form holds all
    /// four fields, the request is then its own retry, and nothing else writes
    /// them. Bodyweight is a number in kilograms or null; a string would be a
    /// unit nobody can check.
    /// </summary>
    public static bool TryReadProfile(
        JsonElement body,
        out LifterProfile profile,
        out string error)
    {
        profile = LifterProfile.Empty;

        if (!GymJson.TryReadOptionalString(body, "experience", GymLimits.MaxTagLength, out var experience, out error)
            || !GymJson.TryReadOptionalString(body, "goal", GymLimits.MaxProfileTextLength, out var goal, out error)
            || !GymJson.TryReadOptionalString(body, "injuries", GymLimits.MaxProfileTextLength, out var injuries, out error))
        {
            return false;
        }

        if (experience is not null && !LifterProfile.Experiences.Contains(experience, StringComparer.Ordinal))
        {
            error = $"'experience' is '{experience}', expected one of "
                + $"{string.Join(", ", LifterProfile.Experiences)}, or null.";
            return false;
        }

        double? bodyweightKg = null;

        if (body.TryGetProperty("bodyweightKg", out var weight) && weight.ValueKind != JsonValueKind.Null)
        {
            if (!GymJson.TryReadDouble(
                body,
                "bodyweightKg",
                GymLimits.MinBodyweightKg,
                GymLimits.MaxBodyweightKg,
                out var read,
                out error))
            {
                return false;
            }

            bodyweightKg = read;
        }

        profile = new LifterProfile(experience, bodyweightKg, goal, injuries);
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// <c>POST /api/gym/workouts</c> — Start.
    ///
    /// The mesocycle is not in the body and is not meant to be: the server
    /// reads it off the user's own pointer document, which is one point read it
    /// is making anyway and one fewer thing a client can get wrong. What the
    /// client does have to send is the date, because only the phone knows what
    /// day it is where the user is standing.
    ///
    /// <c>freestanding: true</c> starts a workout in no block: no week, no day,
    /// and no pointer read. It is a flag rather than the absence of a week and
    /// a day on purpose — a block client that dropped its week by mistake
    /// should get a 400, not a workout quietly filed outside its block. So a
    /// freestanding start that also names a week or a day is refused, and so
    /// is a block start without them.
    ///
    /// <c>exercises</c> is the freestanding start's seed: names to open the
    /// session with, no sets against them — a saved or built-in template, as
    /// the client holds it. A block's seed is the day's plan and comes from the
    /// block, so there it is refused rather than ignored.
    /// </summary>
    public static bool TryReadWorkoutStart(
        JsonElement body,
        out DateOnly date,
        out bool freestanding,
        out int? week,
        out int? dayIndex,
        out IReadOnlyList<string> exercises,
        out string error)
    {
        date = default;
        freestanding = false;
        week = null;
        dayIndex = null;
        exercises = [];

        var value = body.TryGetProperty("date", out var stored) && stored.ValueKind == JsonValueKind.String
            ? stored.GetString()
            : null;

        if (!GymIds.TryReadDate(value, out date, out error)
            || !GymJson.TryReadOptionalBool(body, "freestanding", out freestanding, out error))
        {
            return false;
        }

        if (freestanding)
        {
            foreach (var name in new[] { "week", "dayIndex" })
            {
                if (body.TryGetProperty(name, out var placed) && placed.ValueKind != JsonValueKind.Null)
                {
                    error = $"'{name}' is on a freestanding start. A freestanding workout is in no block, "
                        + "so it has no week and no day; leave both off, or leave off 'freestanding'.";
                    return false;
                }
            }

            return GymJson.TryReadStringList(
                body,
                "exercises",
                GymLimits.MaxPlannedPerDay,
                GymLimits.MaxExerciseNameLength,
                out exercises,
                out error,
                whyShort: "the most a day can plan.");
        }

        if (body.TryGetProperty("exercises", out var unwanted) && unwanted.ValueKind != JsonValueKind.Null)
        {
            error = "'exercises' is on a start in a block. A block's workout opens with its day's plan; "
                + "'exercises' seeds a freestanding one, so send 'freestanding': true with it.";
            return false;
        }

        // The upper bound on the week is the block's, which is not known here.
        // This is the shape check; the endpoint reads the mesocycle and checks
        // the week against its actual length.
        if (!GymJson.TryReadInt(body, "week", 1, GymLimits.MaxWeeks, out var readWeek, out error)
            || !GymJson.TryReadInt(body, "dayIndex", 0, GymLimits.MaxDays - 1, out var readDay, out error))
        {
            return false;
        }

        week = readWeek;
        dayIndex = readDay;
        return true;
    }

    /// <summary>
    /// <c>POST /api/gym/workouts/{id}/entries</c> — the exercise picker.
    ///
    /// <c>expectedEntryCount</c> is how many exercises the session already had
    /// when the user tapped. The server appends only if that still matches, so
    /// a tap whose response was lost and retried adds one exercise rather than
    /// two.
    /// </summary>
    public static bool TryReadEntry(
        JsonElement body,
        out string exerciseName,
        out int expectedEntryCount,
        out string error)
    {
        exerciseName = string.Empty;
        expectedEntryCount = 0;

        return GymJson.TryReadString(
                body,
                "exerciseName",
                GymLimits.MaxExerciseNameLength,
                out exerciseName,
                out error)
            && GymJson.TryReadInt(
                body,
                "expectedEntryCount",
                0,
                GymLimits.MaxEntriesPerSession - 1,
                out expectedEntryCount,
                out error);
    }

    /// <summary>
    /// <c>POST /api/gym/workouts/{id}/sets</c> — the tap that fires thirty or
    /// forty times a session.
    ///
    /// Four required fields and an optional RPE. <c>entryIndex</c> is the
    /// position of the exercise in the session and <c>expectedSetCount</c> how
    /// many sets it already had, which together are what make the append safe
    /// to replay: see <see cref="GymStore.AppendSetAsync"/>.
    /// </summary>
    public static bool TryReadSet(
        JsonElement body,
        out int entryIndex,
        out int expectedSetCount,
        out WorkSet set,
        out string error)
    {
        entryIndex = 0;
        expectedSetCount = 0;
        set = default;

        if (!GymJson.TryReadInt(
                body,
                "entryIndex",
                0,
                GymLimits.MaxEntriesPerSession - 1,
                out entryIndex,
                out error)
            || !GymJson.TryReadInt(
                body,
                "expectedSetCount",
                0,
                GymLimits.MaxSetsPerEntry - 1,
                out expectedSetCount,
                out error)
            || !GymJson.TryReadDouble(body, "weightKg", 0, GymLimits.MaxWeightKg, out var weight, out error)
            || !GymJson.TryReadInt(body, "reps", 1, GymLimits.MaxReps, out var reps, out error)
            || !TryReadRpe(body, out var rpe, out error))
        {
            return false;
        }

        set = new WorkSet(weight, reps, rpe);
        return true;
    }

    /// <summary>
    /// <c>POST /api/gym/workouts/{id}/entries/move</c> — the drag handle.
    ///
    /// <c>from</c> and <c>to</c> are splice indices, not a swap: the entry at
    /// <c>from</c> is removed and reinserted at <c>to</c>, so <c>to</c> is
    /// where it ends up rather than an entry it trades places with. That is
    /// the same convention the front end's own array-move helper uses, so the
    /// index pair a drag produces is the one sent here unchanged.
    ///
    /// <c>exerciseName</c> is what the client believes is at <c>from</c> — not
    /// written anywhere, only checked, and it is how the store tells a fresh
    /// move from a retry of one that already landed: see
    /// <see cref="GymStore.ReorderEntryAsync"/>.
    /// </summary>
    public static bool TryReadEntryMove(
        JsonElement body,
        out int from,
        out int to,
        out string exerciseName,
        out int expectedEntryCount,
        out string error)
    {
        from = 0;
        to = 0;
        exerciseName = string.Empty;
        expectedEntryCount = 0;

        return GymJson.TryReadInt(body, "from", 0, GymLimits.MaxEntriesPerSession - 1, out from, out error)
            && GymJson.TryReadInt(body, "to", 0, GymLimits.MaxEntriesPerSession - 1, out to, out error)
            && GymJson.TryReadString(
                body,
                "exerciseName",
                GymLimits.MaxExerciseNameLength,
                out exerciseName,
                out error)
            && GymJson.TryReadInt(
                body,
                "expectedEntryCount",
                1,
                GymLimits.MaxEntriesPerSession,
                out expectedEntryCount,
                out error);
    }

    /// <summary>
    /// <c>POST /api/gym/workouts/{id}/entries/swap</c> — the machine is taken.
    ///
    /// <c>exerciseName</c> is what the caller believes sits at
    /// <c>entryIndex</c>, and <c>expectedSetCount</c> how many sets it holds;
    /// neither is written, both are the guard. The set count is also what
    /// decides the swap's shape — none logged replaces the exercise, some
    /// logged keeps them and inserts the substitute after — so it is stated by
    /// the client rather than discovered by the server: see
    /// <see cref="GymStore.SwapEntryAsync"/> for the race that prevents.
    ///
    /// <c>to</c> is free text like any exercise name: a variation from the
    /// library, an alternative it suggested, or something typed.
    ///
    /// <c>withSets</c> is optional and false when absent. True says the sets
    /// logged on the exercise were lifted on <c>to</c>, so they go with the
    /// swap rather than staying behind — the correction for curls that were
    /// done on the cable after all, on a finished workout or mid-workout.
    /// </summary>
    public static bool TryReadEntrySwap(
        JsonElement body,
        out int entryIndex,
        out string exerciseName,
        out int expectedEntryCount,
        out int expectedSetCount,
        out string to,
        out bool withSets,
        out string error)
    {
        entryIndex = 0;
        exerciseName = string.Empty;
        expectedEntryCount = 0;
        expectedSetCount = 0;
        to = string.Empty;
        withSets = false;

        if (!GymJson.TryReadInt(
                body,
                "entryIndex",
                0,
                GymLimits.MaxEntriesPerSession - 1,
                out entryIndex,
                out error)
            || !GymJson.TryReadString(
                body,
                "exerciseName",
                GymLimits.MaxExerciseNameLength,
                out exerciseName,
                out error)
            || !GymJson.TryReadInt(
                body,
                "expectedEntryCount",
                1,
                GymLimits.MaxEntriesPerSession,
                out expectedEntryCount,
                out error)
            || !GymJson.TryReadInt(
                body,
                "expectedSetCount",
                0,
                GymLimits.MaxSetsPerEntry,
                out expectedSetCount,
                out error)
            || !GymJson.TryReadString(body, "to", GymLimits.MaxExerciseNameLength, out to, out error)
            || !GymJson.TryReadOptionalBool(body, "withSets", out withSets, out error))
        {
            return false;
        }

        if (entryIndex >= expectedEntryCount)
        {
            error = $"'entryIndex' is {entryIndex} and 'expectedEntryCount' is {expectedEntryCount}, so "
                + "the exercise being swapped is not one the session is said to hold.";
            return false;
        }

        if (to == exerciseName)
        {
            error = $"'to' and 'exerciseName' are both '{to}'. A swap replaces one exercise with "
                + "another; swapping one for itself has nothing to write.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// <c>PUT /api/gym/workouts/{id}/entries/{i}/sets/{j}</c> — correcting a
    /// logged set.
    ///
    /// The set's values exactly as <see cref="TryReadSet"/> takes them, bounded
    /// the same way, so an edit cannot store anything a fresh tap could not.
    /// <c>exerciseName</c> and <c>expectedSetCount</c> are the guard: they are
    /// what the caller believes the entry is and holds, and together they are
    /// what a set index means.
    /// </summary>
    public static bool TryReadSetEdit(
        JsonElement body,
        out string exerciseName,
        out int expectedSetCount,
        out WorkSet set,
        out string error)
    {
        exerciseName = string.Empty;
        expectedSetCount = 0;
        set = default;

        if (!GymJson.TryReadString(
                body,
                "exerciseName",
                GymLimits.MaxExerciseNameLength,
                out exerciseName,
                out error)
            || !GymJson.TryReadInt(
                body,
                "expectedSetCount",
                1,
                GymLimits.MaxSetsPerEntry,
                out expectedSetCount,
                out error)
            || !GymJson.TryReadDouble(body, "weightKg", 0, GymLimits.MaxWeightKg, out var weight, out error)
            || !GymJson.TryReadInt(body, "reps", 1, GymLimits.MaxReps, out var reps, out error)
            || !TryReadRpe(body, out var rpe, out error))
        {
            return false;
        }

        set = new WorkSet(weight, reps, rpe);
        return true;
    }

    /// <summary>
    /// RPE: absent, a literal null, or a number from 5 to 10 on a half step.
    ///
    /// Optional because a set without a rating is still a set, and refusing it
    /// would throw away the reps and the weight along with the rating the user
    /// did not give. The half-step check is worth having where the 2.5 kg one
    /// is not: RPE is a closed scale the design renders as a fixed set of
    /// labels, so 7.3 is not a finer reading, it is a value with nothing to
    /// show for it.
    /// </summary>
    private static bool TryReadRpe(JsonElement body, out double? rpe, out string error)
    {
        rpe = null;
        error = string.Empty;

        if (!body.TryGetProperty("rpe", out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (!GymJson.TryReadDouble(body, "rpe", GymLimits.MinRpe, GymLimits.MaxRpe, out var value, out error))
        {
            return false;
        }

        if (Math.Abs((value * 2) - Math.Round(value * 2)) > 0.0001)
        {
            error = $"'rpe' is {value.ToString(CultureInfo.InvariantCulture)}, which is not a half step. "
                + "The scale runs 5 to 10 in steps of 0.5 and every value on it has a meaning the app "
                + "shows in words; one in between has none.";
            return false;
        }

        // The half step itself, not whatever was inside the tolerance of one.
        // The check above forgives 7.50004 as float noise; stored as sent it
        // would still be 7.50004 in every average, and a retry that sent a
        // clean 7.5 would not compare equal to the set it was retrying.
        rpe = Math.Round(value * 2, MidpointRounding.AwayFromZero) / 2;
        return true;
    }

    /// <summary>
    /// The days of a block, in order.
    ///
    /// Two shapes are accepted, and both are ordinary rather than one being a
    /// legacy path. A string is a day with nothing planned against it —
    /// <c>["Upper A", "Lower A"]</c> — and an object is one that carries a
    /// plan:
    ///
    /// <code>
    /// { "label": "Upper A", "plan": [{ "exerciseName": "Bench Press", "sets": 3 }] }
    /// </code>
    ///
    /// Position rather than an explicit <c>dayIndex</c> in either shape,
    /// because the array's order <em>is</em> the order of the days. Letting the
    /// client send an index as well would be a second way to say the same
    /// thing, and the two disagreeing is a bug with nowhere to surface.
    ///
    /// A plan is optional on the object form and an absent one is empty, not an
    /// error: renaming a day should not require restating what it prescribes.
    /// Note what that means for a PATCH — <c>days</c> is replaced wholesale, so
    /// sending bare labels for a block that had plans clears them. The Plan tab
    /// sends back what it is holding, which is why that is safe there.
    /// </summary>
    private static bool TryReadDays(
        JsonElement body,
        out IReadOnlyList<MesoDay> days,
        out string error)
    {
        days = [];

        if (!body.TryGetProperty("days", out var property) || property.ValueKind == JsonValueKind.Null)
        {
            error = "'days' is missing. Send the days in order, as an array of labels or of "
                + "{label, plan} objects — the position in the array is the dayIndex.";
            return false;
        }

        if (property.ValueKind != JsonValueKind.Array)
        {
            error = $"'days' is {property.ValueKind}, expected an array.";
            return false;
        }

        var length = property.GetArrayLength();

        if (length < GymLimits.MinDays || length > GymLimits.MaxDays)
        {
            error = $"'days' holds {length} entries, outside {GymLimits.MinDays} to {GymLimits.MaxDays}.";
            return false;
        }

        var parsed = new List<MesoDay>(length);
        var index = 0;

        foreach (var day in property.EnumerateArray())
        {
            string label;
            IReadOnlyList<PlannedExercise> plan = [];

            if (day.ValueKind == JsonValueKind.String)
            {
                label = day.GetString()!.Trim();
            }
            else if (day.ValueKind == JsonValueKind.Object)
            {
                if (!GymJson.TryReadString(day, "label", GymLimits.MaxLabelLength, out label, out error))
                {
                    error = $"Day {index} of 'days': {error}";
                    return false;
                }

                if (!TryReadPlan(day, $"Day {index}'s plan", out plan, out error))
                {
                    return false;
                }
            }
            else
            {
                error = $"Day {index} of 'days' is {day.ValueKind}, expected a string label or a "
                    + "{label, plan} object.";
                return false;
            }

            if (label.Length == 0 || label.Length > GymLimits.MaxLabelLength)
            {
                error = $"Day {index} of 'days' has a label of {label.Length} characters, outside 1 "
                    + $"to {GymLimits.MaxLabelLength}.";
                return false;
            }

            parsed.Add(new MesoDay(index, label, plan));
            index++;
        }

        days = parsed;
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// The <c>plan</c> array on one day.
    ///
    /// Targets are a number of sets and nothing else — no weight and no reps,
    /// by the same reasoning <see cref="PlannedExercise"/> records: both are
    /// what the session discovers, and a prescribed one is stale the moment it
    /// is beaten. The bound is the session's own, so a plan cannot prescribe
    /// something the logging screen would refuse to record.
    ///
    /// A <c>reps</c> sent alongside is ignored rather than refused. It is what
    /// an older front end sends, and there is nothing to tell it: the plan it
    /// saves is right in every respect that is still read.
    /// </summary>
    /// <param name="owner">The object carrying the <c>plan</c> — a day, or a
    /// template's body.</param>
    /// <param name="where">What to call it in a refusal, sentence-initial:
    /// "Day 0's plan", "The template's plan".</param>
    private static bool TryReadPlan(
        JsonElement owner,
        string where,
        out IReadOnlyList<PlannedExercise> plan,
        out string error)
    {
        plan = [];
        error = string.Empty;

        if (!owner.TryGetProperty("plan", out var property) || property.ValueKind == JsonValueKind.Null)
        {
            // Absent is empty. A day with nothing planned is the ordinary case,
            // and every day of every block written before planning existed.
            return true;
        }

        if (property.ValueKind != JsonValueKind.Array)
        {
            error = $"{where} is {property.ValueKind}, expected an array of "
                + "{exerciseName, sets} objects.";
            return false;
        }

        var length = property.GetArrayLength();

        if (length > GymLimits.MaxPlannedPerDay)
        {
            error = $"{where} holds {length} exercises, over the "
                + $"{GymLimits.MaxPlannedPerDay} allowed.";
            return false;
        }

        var exercises = new List<PlannedExercise>(length);
        var position = 0;

        foreach (var exercise in property.EnumerateArray())
        {
            if (exercise.ValueKind != JsonValueKind.Object)
            {
                error = $"{where}, entry {position}, is {exercise.ValueKind}, expected an "
                    + "{exerciseName, sets} object.";
                return false;
            }

            if (!GymJson.TryReadString(
                    exercise,
                    "exerciseName",
                    GymLimits.MaxExerciseNameLength,
                    out var exerciseName,
                    out error)
                || !GymJson.TryReadInt(exercise, "sets", 1, GymLimits.MaxSetsPerEntry, out var sets, out error))
            {
                error = $"{where}, entry {position}: {error}";
                return false;
            }

            exercises.Add(new PlannedExercise(exerciseName, sets));
            position++;
        }

        plan = exercises;
        return true;
    }
}

/// <summary>
/// Reading one field out of a request body, with the message that explains a
/// refusal.
///
/// Deliberately unlike <see cref="GymDocument"/>, which reads documents this
/// app wrote and throws when they surprise it. These read what a client sent,
/// where being wrong is ordinary and the useful answer is a 400 naming the
/// field, what arrived in it, and what was expected instead.
/// </summary>
internal static class GymJson
{
    public static bool TryReadString(
        JsonElement body,
        string name,
        int maxLength,
        out string value,
        out string error)
    {
        value = string.Empty;

        if (!body.TryGetProperty(name, out var property))
        {
            error = $"'{name}' is missing.";
            return false;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            error = $"'{name}' is {property.ValueKind}, expected a string.";
            return false;
        }

        var text = property.GetString()!.Trim();

        if (text.Length == 0)
        {
            error = $"'{name}' is empty.";
            return false;
        }

        if (text.Length > maxLength)
        {
            error = $"'{name}' is {text.Length} characters, over the {maxLength} allowed.";
            return false;
        }

        value = text;
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// A text field that may be left off. Absent, null and blank all read as
    /// null — "not known" — rather than as an empty string a screen would have
    /// to tell apart from a value.
    /// </summary>
    public static bool TryReadOptionalString(
        JsonElement body,
        string name,
        int maxLength,
        out string? value,
        out string error)
    {
        value = null;
        error = string.Empty;

        if (!body.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            error = $"'{name}' is {property.ValueKind}, expected a string or null.";
            return false;
        }

        var text = property.GetString()!.Trim();

        if (text.Length > maxLength)
        {
            error = $"'{name}' is {text.Length} characters, over the {maxLength} allowed.";
            return false;
        }

        value = text.Length == 0 ? null : text;
        return true;
    }

    /// <summary>
    /// A short list of words that may be left off, which reads as empty.
    /// Duplicates are refused rather than dropped: a list that names the same
    /// muscle twice was meant to name a different one.
    ///
    /// <paramref name="whyShort"/> finishes the over-length error for a list
    /// whose limit has a reason worth giving. Every list of names or words
    /// comes through here — an exercise's muscles, a gym's kit, the starred
    /// exercises, a freestanding start's seed — and the limit means something
    /// different to each, so the reason is the caller's to give rather than
    /// this method's to assume.
    /// </summary>
    public static bool TryReadStringList(
        JsonElement body,
        string name,
        int maxCount,
        int maxLength,
        out IReadOnlyList<string> values,
        out string error,
        string? whyShort = null)
    {
        values = [];
        error = string.Empty;

        if (!body.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind != JsonValueKind.Array)
        {
            error = $"'{name}' is {property.ValueKind}, expected an array of strings.";
            return false;
        }

        // Counted before anything in it is read. The duplicate check below
        // compares every entry with every one before it, which is nothing at
        // these limits and quadratic in whatever a request sends past them.
        var count = property.GetArrayLength();

        if (count > maxCount)
        {
            error = $"'{name}' has {count} entries, over the {maxCount} allowed"
                + (whyShort is null ? "." : $" — {whyShort}");
            return false;
        }

        var read = new List<string>(count);

        foreach (var element in property.EnumerateArray())
        {
            var text = element.ValueKind == JsonValueKind.String ? element.GetString()!.Trim() : null;

            if (string.IsNullOrEmpty(text) || text.Length > maxLength)
            {
                error = $"'{name}' holds {element.GetRawText()}, expected a non-empty string of at "
                    + $"most {maxLength} characters.";
                return false;
            }

            if (read.Contains(text, StringComparer.OrdinalIgnoreCase))
            {
                error = $"'{name}' names '{text}' twice.";
                return false;
            }

            read.Add(text);
        }

        values = read;
        return true;
    }

    public static bool TryReadInt(
        JsonElement body,
        string name,
        int minimum,
        int maximum,
        out int value,
        out string error)
    {
        value = 0;

        if (!body.TryGetProperty(name, out var property))
        {
            error = $"'{name}' is missing.";
            return false;
        }

        if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out var number))
        {
            error = $"'{name}' is {property.GetRawText()}, expected a whole number.";
            return false;
        }

        if (number < minimum || number > maximum)
        {
            error = $"'{name}' is {number.ToString(CultureInfo.InvariantCulture)}, outside "
                + $"{minimum.ToString(CultureInfo.InvariantCulture)} to "
                + $"{maximum.ToString(CultureInfo.InvariantCulture)}.";
            return false;
        }

        value = number;
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// A flag that may be left off: absent or null reads as false, anything
    /// other than a JSON boolean is refused rather than guessed at — a
    /// <c>"false"</c> string that read as true would move sets nobody meant to.
    /// </summary>
    public static bool TryReadOptionalBool(
        JsonElement body,
        string name,
        out bool value,
        out string error)
    {
        value = false;
        error = string.Empty;

        if (!body.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            error = $"'{name}' is {property.GetRawText()}, expected true or false.";
            return false;
        }

        value = property.GetBoolean();
        return true;
    }

    public static bool TryReadDouble(
        JsonElement body,
        string name,
        double minimum,
        double maximum,
        out double value,
        out string error)
    {
        value = 0;

        if (!body.TryGetProperty(name, out var property))
        {
            error = $"'{name}' is missing.";
            return false;
        }

        if (property.ValueKind != JsonValueKind.Number)
        {
            error = $"'{name}' is {property.GetRawText()}, expected a number.";
            return false;
        }

        var number = property.GetDouble();

        // JSON has no NaN or infinity literal, but a number too large for a
        // double parses to infinity rather than failing — and an infinite
        // weight would serialize back out as something no JSON reader accepts.
        if (!double.IsFinite(number))
        {
            error = $"'{name}' is {property.GetRawText()}, which is not a finite number.";
            return false;
        }

        if (number < minimum || number > maximum)
        {
            error = $"'{name}' is {number.ToString(CultureInfo.InvariantCulture)}, outside "
                + $"{minimum.ToString(CultureInfo.InvariantCulture)} to "
                + $"{maximum.ToString(CultureInfo.InvariantCulture)}.";
            return false;
        }

        value = number;
        error = string.Empty;
        return true;
    }
}
