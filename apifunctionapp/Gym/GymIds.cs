using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ApiFunctionApp.Gym;

/// <summary>
/// How a document in db/gym is named, in one place.
///
/// Every id is <c>{type}_{natural key}</c>, joined with an underscore rather
/// than a pipe because these appear in route segments — <c>GET
/// /api/gym/workouts/session_2026-09-03</c> — and an underscore needs no
/// percent-encoding. The prefix is not what queries filter on; <c>type</c> is.
/// It is there so a document says what it is at a glance, and so an id can be
/// rebuilt from a type and a natural key without ambiguity.
///
/// Three of the six natural keys are the caller's to construct, and that is the
/// point of them:
///
/// <list type="bullet">
/// <item>A user document is <c>user_{objectId}</c>, so "which block am I in" is
/// a point read with nothing looked up first. The preferences document is
/// <c>preferences_{objectId}</c>, for the same reason.</item>
/// <item>A session is <c>session_{local date}</c>, so resuming today's workout
/// is a point read on today's date — no "which mesocycle, which cell was I on"
/// round trip in front of it.</item>
/// </list>
///
/// The mesocycle and the day template are the exceptions: their natural keys
/// are generated — by the client, so that a resent create names the same
/// document, or here when it sends none — because nothing about either one is
/// unique enough to name it by. A template's name least of all — it is
/// renameable, and two of them may share one.
///
/// A custom exercise goes the other way. Its name <em>is</em> its identity —
/// plans and sessions store exercises by name, so two records with one name
/// would be two descriptions of the same history — and its id is derived from
/// that name. See <see cref="Exercise"/>.
/// </summary>
internal static class GymIds
{
    public const string UserType = "user";
    public const string MesocycleType = "mesocycle";
    public const string SessionType = "session";
    public const string TemplateType = "template";
    public const string ExerciseType = "exercise";
    public const string PreferencesType = "preferences";

    private const string UserPrefix = "user_";
    private const string MesocyclePrefix = "meso_";
    private const string SessionPrefix = "session_";
    private const string TemplatePrefix = "template_";
    private const string ExercisePrefix = "exercise_";
    private const string PreferencesPrefix = "preferences_";

    /// <summary>
    /// The date format a session is keyed on: ISO, and never anything else.
    ///
    /// Lexical order is chronological order under this format, which is what
    /// lets History sort on <c>c.id</c> — a single-property ORDER BY the range
    /// index already serves, with no composite index to declare. A day-first
    /// format would sort by day-of-month and buy nothing.
    /// </summary>
    private const string DateFormat = "yyyy-MM-dd";

    /// <summary>
    /// The oldest date a session may be filed under.
    ///
    /// Not a real constraint on anyone's training history — it is a guard
    /// against a client with a broken clock or a date field that never got
    /// filled in, both of which would otherwise mint a document nobody looks
    /// for again.
    /// </summary>
    private static readonly DateOnly OldestSessionDate = new(2020, 1, 1);

    public static string User(string objectId) => UserPrefix + objectId;

    /// <summary>
    /// The user's exercise preferences — favourites and recently used — one
    /// document per user, built from the principal like the pointer, so reading
    /// it is a point read with nothing looked up first.
    /// </summary>
    public static string Preferences(string objectId) => PreferencesPrefix + objectId;

    public static string Mesocycle(string mesoId) => MesocyclePrefix + mesoId;

    /// <summary>
    /// The bare mesocycle id, as <c>user.currentMesoId</c> and
    /// <c>session.mesoId</c> carry it and as it appears in routes and query
    /// strings.
    ///
    /// References are stored without the prefix and the document's own id has
    /// it, which reads as an inconsistency and is the shape the data model
    /// specifies: the prefix belongs to the document, not to the identifier.
    /// This is the one place that has to know the difference.
    /// </summary>
    public static string StripMesocyclePrefix(string documentId) =>
        documentId.StartsWith(MesocyclePrefix, StringComparison.Ordinal)
            ? documentId[MesocyclePrefix.Length..]
            : documentId;

    /// <summary>
    /// The first session id for a date. A genuine two-a-day suffixes off this
    /// one — see <see cref="SessionOnDate"/>.
    /// </summary>
    public static string Session(DateOnly date) =>
        SessionPrefix + date.ToString(DateFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// The nth session on a date, one-based: the first is
    /// <c>session_2026-09-03</c> and the second <c>session_2026-09-03_2</c>.
    ///
    /// Suffixing only on collision is what keeps the common case constructible
    /// by the client. One session per day is how this is actually used, so the
    /// date alone is the id almost always, and the suffix exists because the
    /// alternative — refusing the second session of a day, or overwriting the
    /// first — is worse than an id the client has to be told.
    /// </summary>
    public static string SessionOnDate(DateOnly date, int ordinal) =>
        ordinal <= 1
            ? Session(date)
            : $"{Session(date)}_{ordinal.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Reads the phone's local date off a request body, or says what is wrong
    /// with it.
    ///
    /// The date is sent by the client and cannot be derived here. This API runs
    /// in UTC, and a 21:00 session in Oslo is already tomorrow in UTC for half
    /// the year — deriving it server-side would file evening workouts under the
    /// wrong day, and the day is the session's identity. So it comes from the
    /// device that knows what day it is where the user is standing.
    ///
    /// Which is also why the upper bound is generous: a phone can legitimately
    /// be a day ahead of UTC, and a user filing yesterday's session from bed is
    /// ordinary rather than suspicious. What is rejected is a date no clock
    /// produces.
    /// </summary>
    public static bool TryReadDate(string? value, out DateOnly date, out string error)
    {
        date = default;

        if (string.IsNullOrWhiteSpace(value))
        {
            error = "'date' is missing. Send the phone's own local date as YYYY-MM-DD — the server "
                + "runs in UTC and cannot work out what day it is where you are.";
            return false;
        }

        if (!DateOnly.TryParseExact(
                value,
                DateFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed))
        {
            error = $"'date' is '{value}', which is not YYYY-MM-DD. The format is not cosmetic: "
                + "session ids are the date, and ISO order is what makes them sort chronologically.";
            return false;
        }

        // A day either side of UTC today covers every timezone on the planet,
        // so anything past it is a clock rather than a traveller.
        var latest = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);

        if (parsed < OldestSessionDate || parsed > latest)
        {
            error = $"'date' is {value}, outside {OldestSessionDate.ToString(DateFormat, CultureInfo.InvariantCulture)} "
                + $"to {latest.ToString(DateFormat, CultureInfo.InvariantCulture)}. That range is a broken-clock "
                + "guard, not a limit on your training history — the upper end is already a day past UTC today "
                + "so that no real timezone falls outside it.";
            return false;
        }

        date = parsed;
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// A new mesocycle id, bare: references carry it without the prefix.
    /// </summary>
    public static string NewMesocycleId() => NewUlid();

    /// <summary>
    /// A new template id, <em>with</em> its prefix — unlike a mesocycle id.
    ///
    /// Nothing references a template, so there is no second form of the
    /// identifier for a reference to carry, and the document id is what routes
    /// and responses use as-is. That is the session's shape rather than the
    /// mesocycle's, and it is the shape to copy when a new document type has no
    /// references pointing at it: one identifier, no strip-the-prefix rule to
    /// remember.
    /// </summary>
    public static string NewTemplateId() => TemplatePrefix + NewUlid();

    /// <summary>
    /// A custom exercise's id, from its name: <c>exercise_</c> and the first
    /// 128 bits of a SHA-256 over the name as it is compared — lowercased, with
    /// every run of whitespace one space.
    ///
    /// Derived rather than generated because the name is the identity. Plans
    /// and sessions store an exercise by name, so a second record called
    /// "Cable Crunch" would be a second description of the one history, and
    /// which of them a chart believed would be an accident. With the id built
    /// from the name, a create of a name that already exists is a 409 from
    /// Cosmos itself — uniqueness costs no query and no index on <c>name</c>,
    /// which this container does not keep — and a create retried after a lost
    /// response cannot make a second copy.
    ///
    /// A hash rather than a slug of the name: names are typed on a Norwegian
    /// phone, and a slug that dropped every letter outside ASCII would make
    /// "Knebøy" and "Kneby" the same exercise. Case and spacing are folded
    /// because "cable crunch" and "Cable  Crunch" are one exercise misspelled,
    /// not two.
    /// </summary>
    public static string Exercise(string name)
    {
        var folded = string.Join(
            ' ',
            name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToLowerInvariant();

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(folded), hash);

        return ExercisePrefix + Convert.ToHexStringLower(hash[..16]);
    }

    /// <summary>
    /// Crockford's alphabet: no I, L, O or U, so an id read aloud or copied by
    /// hand has no character that can be confused for another.
    /// </summary>
    private const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    /// <summary>
    /// A ULID, lowercase Crockford base32.
    ///
    /// 48 bits of millisecond timestamp followed by 80 bits of randomness, so
    /// ids sort by the moment they were created and collide never in practice.
    /// The sort order is the reason for choosing this over a GUID: the data
    /// model leaves <c>createdAt</c> off the mesocycle and the template alike
    /// because nothing read it, and an id that is already in creation order
    /// means both lists get newest-first off the index Cosmos keeps on
    /// <c>id</c> anyway.
    /// </summary>
    private static string NewUlid()
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        Span<byte> randomness = stackalloc byte[10];
        RandomNumberGenerator.Fill(randomness);

        // 128 bits as one big-endian buffer — the 48-bit timestamp first, so
        // the base32 encoding below comes out in time order.
        Span<byte> value = stackalloc byte[16];

        for (var i = 0; i < 6; i++)
        {
            value[5 - i] = (byte)(timestamp >> (8 * i));
        }

        randomness.CopyTo(value[6..]);

        // 26 characters of 5 bits each would be 130 bits and there are 128, so
        // the first character carries 3 bits — never above '7' — and the other
        // twenty-five follow in whole strides. Shifting a rolling window rather
        // than converting to a big integer keeps this allocation-free.
        Span<char> id = stackalloc char[26];
        var bitOffset = 0;

        for (var i = 0; i < 26; i++)
        {
            var bits = i == 0 ? 3 : 5;
            var accumulated = 0;

            for (var b = 0; b < bits; b++)
            {
                var byteIndex = bitOffset >> 3;
                var bit = (value[byteIndex] >> (7 - (bitOffset & 7))) & 1;
                accumulated = (accumulated << 1) | bit;
                bitOffset++;
            }

            id[i] = Alphabet[accumulated];
        }

        return new string(id);
    }

    /// <summary>
    /// Whether a client's id for something it is creating is one this could
    /// have minted: a lowercase ULID, stamped within a day of now.
    ///
    /// The client chooses the id so that a create resent after a lost response
    /// names the same document as the first attempt. The shape is checked
    /// because the lists sort on it, and the timestamp for the same reason: a
    /// phone with its clock set to next year would otherwise file a block that
    /// stays at the top of the list until then. A day either way is the slack
    /// <see cref="TryReadDate"/> allows, and far longer than a resend waits.
    /// </summary>
    public static bool IsNewUlid(string id)
    {
        // 26 characters hold 130 bits and a ULID is 128, so the first is
        // never above 7.
        if (id.Length != 26 || id[0] > '7')
        {
            return false;
        }

        long timestamp = 0;

        for (var i = 0; i < id.Length; i++)
        {
            var value = Alphabet.IndexOf(id[i]);

            if (value < 0)
            {
                return false;
            }

            // The first ten characters are the 48-bit timestamp.
            if (i < 10)
            {
                timestamp = (timestamp << 5) | (uint)value;
            }
        }

        var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - timestamp;

        return Math.Abs(age) <= (long)TimeSpan.FromDays(1).TotalMilliseconds;
    }

    /// <summary>The same, for a template's id, which carries its prefix.</summary>
    public static bool IsNewTemplateId(string id) =>
        id.StartsWith(TemplatePrefix, StringComparison.Ordinal) && IsNewUlid(id[TemplatePrefix.Length..]);

    /// <summary>
    /// Whether a string is safe to use as an id we were handed rather than one
    /// we built.
    ///
    /// Mesocycle and session ids arrive in route segments and query strings, so
    /// they reach Cosmos as a point-read key or as a query parameter. The
    /// parameter is bound rather than interpolated, so this is not an injection
    /// guard — it is a guard against ids Cosmos itself refuses (<c>/</c>,
    /// <c>\</c>, <c>#</c>, <c>?</c> and control characters are all illegal in a
    /// document id) coming back as an opaque 400 from the SDK instead of an
    /// answer that says which value was wrong.
    /// </summary>
    public static bool IsWellFormed(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 255)
        {
            return false;
        }

        // A loop over the span rather than `id.All(…)`. This is on the hot
        // path — every set-tap goes through it — and the LINQ form boxes the
        // string into an IEnumerable<char> and allocates an enumerator to walk
        // characters that are already sitting contiguously in memory.
        foreach (var c in id.AsSpan())
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or ':'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether a route segment names a session document and nothing else.
    ///
    /// A session id is the document id as-is — unlike a mesocycle id, which is
    /// prefixed before it reaches Cosmos — so the workout routes point-read,
    /// patch and delete whatever id they are handed. Without this check,
    /// <c>DELETE /gym/workouts/user_{oid}</c> would remove the caller's own
    /// pointer document, <c>DELETE /gym/workouts/meso_…</c> would remove a
    /// block out from under its sessions, and a submit would write a
    /// <c>status</c> onto a document that has none. All within the caller's
    /// own partition, but every one of them is a state this API otherwise
    /// promises it cannot produce.
    /// </summary>
    public static bool IsSessionId(string? id) =>
        IsWellFormed(id) && id!.StartsWith(SessionPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Whether a route segment names a template document and nothing else.
    ///
    /// The same guard as <see cref="IsSessionId"/> and for the same reason: a
    /// template id reaches Cosmos as a point-write or delete key exactly as it
    /// arrived, so without this <c>DELETE /gym/templates/user_{oid}</c> would
    /// take the caller's own pointer document with it and a PUT at a session id
    /// would overwrite a logged workout with a template. Inside the caller's
    /// own partition in both cases, and both are states this API otherwise
    /// promises it cannot reach.
    /// </summary>
    public static bool IsTemplateId(string? id) =>
        IsWellFormed(id) && id!.StartsWith(TemplatePrefix, StringComparison.Ordinal);

    /// <summary>
    /// Whether a route segment names a custom exercise document and nothing
    /// else — the same guard as <see cref="IsTemplateId"/>, for the same
    /// reason: the id reaches Cosmos as a write or delete key as it arrived.
    /// </summary>
    public static bool IsExerciseId(string? id) =>
        IsWellFormed(id) && id!.StartsWith(ExercisePrefix, StringComparison.Ordinal);
}
