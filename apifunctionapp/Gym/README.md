# The gym logger's API

What the front end calls, and the three behaviours it has to know about that
are not obvious from the route list. Everything here is served by
`func-nygdev-api` and stored in `nygdev-cosmos-db` / `db` / `gym`.

The data model behind it is `DATA-MODEL.md` in the design handoff bundle, and
`API-CHANGES.md` beside it is the delta from the prototype's turn 2b. This file
is the contract as built.

---

## Before anything else

**Base URL** — `https://func-nygdev-api.azurewebsites.net/api`. The
`api_function_app_hostname` terraform output is the authority on the host.

**Every call needs a bearer token.** The endpoints are anonymous at the
Functions level — a browser cannot keep a function key secret — and are gated
instead on the principal Easy Auth builds from the token. Sign in as the
**GymLog** registration (`gymlog_client_id`, `f6922f08-…`): the platform checks
both that the token was minted *for* that registration and that it was obtained
*by* it, so a front end with a registration of its own is turned away with a 403
until that client id is added to `allowed_applications` in
`terraform/consumption.tf`.

A call with no token, or one the platform rejected, gets a **401 with an empty
body** and `WWW-Authenticate: Bearer` rather than a redirect — Easy Auth
enforces the sign-in (`require_authentication` with `Return401`) and answers
before any function runs, so that 401 is not JSON. Treat any 401 as "sign in
again", whatever its body. The CORS headers are on it, so a browser can read
the status.

**Preflights are not cached, and cannot be made to be.** Every authenticated
call carries `Authorization`, so the browser sends an `OPTIONS` first, and the
answer has no `Access-Control-Max-Age` — so it sends one again before nearly
every set-tap. That is the platform, not this code: the App Service CORS module
answers every preflight before Easy Auth and before any function runs, and
`site_config.cors` has no max-age setting to give it. Moving CORS into the app
does not get round it either — an `OPTIONS` the platform module does not answer
reaches Easy Auth, which turns it away with the same empty 401 as any call with
no token (checked: an `OPTIONS` with no `Origin` gets exactly that). Leave it.

**The user is the token.** Nothing takes a user id — the Entra object id off the
validated principal is the Cosmos partition key, and it is never read from a
route, a query string or a body.

**Errors are JSON.** `{ok: false, error: "<code>", message: "<prose>", detail}`.
Branch on `error`; the message is written to be shown or logged as-is.

---

## The three behaviours to build around

### 1. `alreadyRecorded` is success

`POST …/sets`, `POST …/entries` and `DELETE …/sets/{i}` each carry the count the
client believes the session holds. The write applies only while that is still
true, so a request whose response was lost and was retried cannot apply twice —
it comes back `200 {alreadyRecorded: true}` instead.

**Treat that as success.** It means the first attempt landed. It is what makes
the one-tap "Log same again" button safe to hammer, and it is the whole answer
to offline drafts: a queue of taps replayed on reconnect is safe by
construction, with no reconciliation to write.

A `409 count_mismatch` is the other outcome — the client's copy is stale. It
carries `expected` and `actual`; re-read the workout and log again from what it
holds. Nothing was written.

### 2. A cell can hold more than one session

Sessions are keyed on the calendar date, not on `(meso, week, dayIndex)`, so the
prototype's rule "re-logging a completed day overwrites it" is gone. Tapping
Start on a cell that already has a submitted workout files a **second** session
on today's date, with id `session_2026-09-03_2`.

This needs a UI answer that does not exist in the prototype: most likely the
block map cell shows the most recent session and offers a way to see or delete
the other. `DELETE /gym/workouts/{id}` is there for the second half of that.

### 3. The date comes from the phone

`POST /gym/workouts` takes `date` as `YYYY-MM-DD` **in the phone's timezone**.
The server cannot derive it — the API runs in UTC and a 21:00 session in Oslo is
already tomorrow in UTC for half the year, so a server-derived date would file
evening workouts under the wrong day. The date is the session's identity.

---

## The exercise library is not here

`GET /exercises` does not exist. The built-in library is identical for every
user and changes when the app ships, so it is a static file on the CDN:

```
https://nygdevcdn.blob.core.windows.net/data/gym-exercises.json
```

Anonymous-read, `Cache-Control: public, max-age=86400`. Fetch it once and cache
it. The source is `gym/exercises.json` in this repository; the
`gym_exercise_library_url` terraform output is the authority on the URL.

```jsonc
{
  "version": "2026-12-07",
  "equipment": ["Bar", "Dumbbell", "Cable", "Machine", "Bodyweight"],
  "kit": [{ "kind": "Free weights", "items": ["Barbell", "EZ Bar", "Dumbbells"] }],
  "exercises": [
    {
      "name": "Preacher Curl", "equipment": "Bar", "group": "Arms", "muscles": ["Biceps"],
      "pattern": "curl", "variationOf": "Bicep Curl",
      "needs": ["EZ Bar", "Preacher Bench"],
      "alternatives": ["Concentration Curl", "Cable Curl"],
      "cues": ["Armpits snug against the top of the pad"]
    }
  ]
}
```

Everything but `name` and `equipment` is optional: what the exercise needs
from a gym's `kit`, what a weight logged on it means (`load`, `perSide`), what
it trains and is a variation of, what to swap it for, and how to do it.
`gym/README.md` has the rules. Nothing here reads any of it — an entry is a
name, and a variation is just another name.

Custom exercise names are not in it and never will be: they are the user's, so
they post inline with the entry. A user can *describe* one of their own — in
the library's own fields — through `/gym/exercises` below, and the front ends
merge those into this list; the entry still holds only the name.

## The built-in day templates are not here either

Same file, same reasoning, one blob along:

```
https://nygdevcdn.blob.core.windows.net/data/gym-templates.json
```

A **day template** is a named plan — `Push`, `Lower A` — that the Plan tab drops
into a day of a block. The ones that ship are identical for every user, so they
are a blob; the ones a user saves are theirs, so they are the four routes below.
The front end reads both and shows them in one picker. Source is
`gym/templates.json` in this repository and `gym_template_library_url` is the
authority on the URL.

```jsonc
{
  "version": "2026-09-04",
  "templates": [
    {
      "id": "builtin_push",
      "name": "Push",
      "plan": [{ "exerciseName": "Bench Press", "sets": 4 }]
    }
  ]
}
```

The id prefix is what tells the two apart on the client: `builtin_` from this
file, `template_` from the API. Only the second kind can be replaced or deleted.

---

## Routes

### `GET /gym/mesocycles/current`

Everything Today and the block map need, in one call.

```jsonc
{
  "ok": true,
  "mesocycle": {
    "id": "01k4…",                       // bare id — this is what routes take
    "name": "Meso 3 — Upper/Lower",
    "weeks": 5,
    "days": [
      {
        "dayIndex": 0,
        "label": "Upper A",
        "plan": [{ "exerciseName": "Bench Press", "sets": 3 }]
      }
    ]
  },
  "sessions": [
    {
      "id": "session_2026-09-03",
      "week": 2, "dayIndex": 1, "status": "submitted",
      "exerciseCount": 3, "setCount": 15, "volumeKg": 8760, "avgRpe": 7.6
    }
  ],
  "favorites": ["Bench Press", "Landmine Press"],
  "recent": ["Squat", "Romanian Deadlift", "Leg Press"],
  "gyms": [{ "name": "Home", "has": ["Barbell", "Rack", "Bench", "Dumbbells", "Pull-up Bar"] }],
  "swaps": [{ "exerciseName": "Squat", "to": ["Hack Squat", "Leg Press"] }]
}
```

`"mesocycle": null` with an empty `sessions` is a **first run**, not an error —
nobody has planned a block yet. Sessions come back newest first.

`favorites`, `recent`, `gyms` and `swaps` are the picker's: see **Favourites
and recently used**, **Gyms** and **Your own swaps** below. They ride along
here, read beside the pointer, so the logger needs no call of its own for
them; all four are always present, and empty is ordinary.

### `POST /gym/mesocycles`

```jsonc
{ "name": "Autumn block", "weeks": 5, "days": ["Upper A", "Lower A"] }
```

`weeks` 3–8, `days` 2–6 entries; the position in the array is the `dayIndex`.
Creating is also switching — the new block becomes current in the same
transaction, so there is no separate activate call. **201** with
`{ok, mesocycle}`.

An optional `id` makes the create **safe to retry**: a lowercase ULID the client
mints, stamped within a day of now. Send the same one again after a lost
response and the answer is the block the first attempt stored, still a 201, with
nothing written. Without it the API mints an id, and a retry is a second block.

A day may be a bare label, as above, or an object carrying what it prescribes:

```jsonc
{
  "name": "Autumn block",
  "weeks": 5,
  "days": [
    { "label": "Upper A", "plan": [
      { "exerciseName": "Bench Press", "sets": 3 },
      { "exerciseName": "Barbell Row", "sets": 4 }
    ]},
    "Lower A"
  ]
}
```

Both shapes are ordinary; neither is a legacy path. `plan` is optional and an
absent one is empty, so renaming a day never requires restating what it does.

A day left unplanned does not stay that way for long: the first workout
submitted against it becomes its plan, exercises and set counts as they were
logged. See `POST /gym/workouts/{id}/submit`. Planning by training is a first
class way to fill a block in — write the labels, log week one, and week two is
seeded from it.

**The plan hangs off the day, not off a cell**, so every week's "Upper A"
shares it. That follows from days being labelled rather than scheduled, and it
keeps a block one small document instead of up to 48 planned ones. Planning a
single week differently — a deload week most of all — is what this gives up.

Targets are **a set count only**. No target weight and no target reps: both are
what a session discovers, and a prescribed one is stale the moment it is beaten.
Sets are bounded by the session's own cap, so a plan cannot prescribe something
the logging screen would refuse to record. At most 20 exercises to a day.

A `reps` sent on a planned exercise is **ignored**, not refused, and blocks
written while reps were planned still carry one — the field is dead rather than
wrong, so nothing needs backfilling. How hard a set should be is not planned
either: the front end reads a target of reps left in the tank off the week's
position in the block, ramping to none in the last training week and to a full
tank through the final week, which it treats as a rest week. That rest week runs
the same exercises at **half** these sets, rounded up. Both are functions of
`weeks` and the session's `week`, both already on the wire, so the API neither
stores nor sends either one — `sets` here is what a training week asks for.

### `PATCH /gym/mesocycles/{mesoId}`

Same three fields, all optional; an absent one is left alone. Sending none is a
no-op rather than an error. **200** with the updated mesocycle.

`days` is replaced **wholesale** when it is sent, plans included — so sending
bare labels for a block that had plans clears them. That is why the Plan tab
sends back the whole array it is holding rather than a diff.

Editing weeks or days never deletes a workout — sessions are keyed on their date
rather than their position, so cells outside the new bounds are simply hidden.

### `GET /gym/mesocycles`

Every block this user has planned, newest first — the Plan tab's block list.

```jsonc
{
  "ok": true,
  "mesocycles": [
    {
      "id": "01k4…",
      "name": "Meso 3 — Upper/Lower",
      "weeks": 5,
      "days": [{ "dayIndex": 0, "label": "Upper A" }],
      "isCurrent": true,
      "sessionCount": 14,
      "submittedCount": 13
    }
  ],
  "favorites": ["Bench Press"],
  "recent": ["Squat"],
  "profile": { "experience": "intermediate", "bodyweightKg": 82 },
  "gyms": [],
  "swaps": []
}
```

An empty array is a **first run**, the same as `"mesocycle": null` on
`/current`. Sorted by id, which is a ULID, so newest-first costs nothing.
`favorites`, `recent`, `gyms` and `swaps` are the same four lists `/current`
carries, here for the planner. `profile` is the lifter's profile (see below),
`{}` until one is saved; `/current` does not carry it, since nothing on the
phone reads it.

The two counts are there so the delete below can say what it is about to take.
Volume is deliberately not — it needs the sets, and the sets are the expensive
half of a session document. A confirmation that wants to say "8.4t of recorded
volume" reads `GET /gym/workouts?mesoId=` for the one block it is asking about,
rather than every block paying for it on every list.

### `PUT /gym/mesocycles/current`

```jsonc
{ "mesoId": "01k4…" }
```

Points the user at an existing block. **200** with `{ok, mesocycle}`.

Creating a block already switches to it in the same transaction, so this exists
for the case that had no answer before there was a list: opening one of the
others. Idempotent — switching to the block you are on writes what is already
there.

**404 `no_such_mesocycle`** if the id is not in this user's log. The read in
front of the write is the point: a pointer naming a block that is not there is
the one state `/current` cannot answer, and it reports that as a 500
`dangling_mesocycle` precisely because nothing here is supposed to produce it.

### `DELETE /gym/mesocycles/{mesoId}`

Deletes a block **and every session logged in it**.

```jsonc
{ "ok": true, "id": "01k4…", "deleted": true, "sessionsDeleted": 14, "currentMesoId": "01k3…" }
```

Read that cascade before calling it. Everywhere else this API goes out of its
way not to destroy a logged workout — re-logging a day files a second session
rather than overwriting the first, because losing one to a mistyped tap is the
worse failure. This call is the deliberate exception, and it is deliberate
because refusing while the block holds anything would make clearing a
mis-created block a session-by-session chore.

**So the confirmation is the client's, and it is not optional.** There is no
undo here and no soft delete anywhere in this API. `sessionCount` on the list
above is what a confirmation names; `GET /gym/workouts?mesoId=` is where the
volume behind it comes from.

`currentMesoId` says where the pointer landed. Deleting the block you are
standing in repoints it at the newest block left, or clears it when there is
none — which is the first-run state rather than a broken one, so the field is
`null` both when nothing moved and when nothing is left. Either way it is there
so the client does not have to guess whether to reload.

**Safe to retry.** Sessions are deleted first and the block document last, so
an interrupted cascade leaves a block that still lists and still opens holding
fewer sessions; a second call finishes it. A call for a block already gone is a
**404 `no_such_mesocycle`**, which after a lost response is the retry finding
the first one finished.

It is batched rather than atomic — Cosmos caps a transactional batch at 100
operations and a block can hold up to 480 sessions, ten to a date across 48
cells. Each batch is atomic; the sequence is resumable, which the ordering
above is what makes acceptable.

**A workout started mid-delete goes with the block.** Starting one writes the
block — the session and its `sessionCount` going up are one batch — so every
batch of the cascade, and the final delete of the block itself, is guarded on
the ETag the block had when its sessions were listed, each batch handing the
next the ETag its own patch left. Anything else that writes the block in
between fails the next batch with nothing applied, and the cascade lists the
sessions again and carries on. Without the guard, a Start landing after the
list survived the cascade as a session filed under a block that no longer
exists, which no list of a block's sessions can reach. Three passes, then a
**502 `storage_error`** that says a workout is being logged into the block;
what was deleted stays deleted, and retrying finishes it once nobody is.

### Day templates

A template is `{id, name, plan}`, where `plan` is exactly what a day's is —
`[{exerciseName, sets}]`. That is not a coincidence: **applying a template is a
copy**, so there is no route here that writes one into a block and there is not
meant to be. The Plan tab already holds the whole block as a local draft and
already sends `days` back wholesale on Save, so dropping a template into a day
is an array assignment on the client followed by the PATCH that was going to
happen anyway. A route for it would be a second way to write `days`, racing the
first.

The consequence worth knowing: nothing on a block records where a day's plan
came from. Renaming or deleting a template cannot reach back into a block filled
from it, which is what makes both safe to do with no confirmation and no
cascade — the opposite end of the scale from `DELETE /gym/mesocycles/{id}`.

#### `GET /gym/templates`

The user's own, newest first. `{ok: true, templates: [...]}`. An empty array is
ordinary rather than a first run: the picker is not empty without them, because
the built-ins come from the CDN regardless.

#### `POST /gym/templates`

```jsonc
{ "name": "Push", "plan": [{ "exerciseName": "Bench Press", "sets": 4 }] }
```

**201** with `{ok, template}`, `id` minted as `template_{ULID}` — or the one
sent. An optional `id` in that form makes the save safe to retry, the way it
does for a block above.

An **empty `plan` is refused**, unlike a day's. A day with nothing planned is the
ordinary starting state — you name it before you fill it — but a template *is*
the exercises it drops into a day, so an empty one is a name that does nothing.

Names are not unique and nothing here checks them: two templates called "Push"
is a thing a person can want, and the id is the identity. The front end's own
convention is the narrower one — saving under a name you already have re-saves
that template through the PUT below rather than filing a near-duplicate beside
it — and that is the client's reading, not a rule.

**409 `template_limit`** at 50 saved templates. A guard against a client saving
in a loop, in the same spirit as `date_full`.

#### `PUT /gym/templates/{templateId}`

Same body. Both fields are always sent — a template is two of them — so `plan`
replaces wholesale and there is no partial-edit PATCH the way there is on a
mesocycle. **200** with `{ok, template}`.

#### `DELETE /gym/templates/{templateId}`

**200** `{ok, id, deleted: true}`. Nothing cascades; see above.

Both of these answer **404 `no_such_template`**, which after a lost response on
a delete is the retry finding the first one finished.

### Custom exercises

An exercise of the user's own, in the shipped library's shape so a client can
put it beside the CDN's list without translating it:

```jsonc
{
  "id": "exercise_3f9a…",
  "name": "Landmine Press",
  "equipment": "Bar",
  "group": "Shoulders",
  "muscles": ["Front Delts", "Chest", "Triceps"],
  "variationOf": "Overhead Press",
  "pattern": "vertical-push",
  "needs": ["Barbell", "Landmine"],
  "load": "total",
  "perSide": true,
  "alternatives": ["Dumbbell Shoulder Press", "Arnold Press"],
  "cues": ["Bar end in the landmine, the other end at your shoulder", "Press up and slightly forward"]
}
```

Only `name` is required; the rest are optional and absent reads as unknown,
exactly as in the library. Most vocabularies — the eight groups, the fifteen
muscles, the equipment list, the kit, the movement patterns — are the library's
and are not checked here, since this API has never read that file; a value
outside them simply matches nothing. At most three muscles, main one first;
at most 12 kit items in `needs`, 6 `alternatives` (never the exercise itself)
and 6 `cues` of up to 120 characters.

`load` is the exception, and is one of `total`, `per-hand`, `added` or
`assisted` — what a weight logged on the exercise means, with absent meaning
the equipment's usual (`gym/README.md` has the table). It is checked because a
misspelt one would be read as that default, and every weight already logged
under the name would quietly mean something else. `perSide` is a JSON boolean
or absent, and is only ever sent back as `true`.

An empty list is not stored and comes back absent, so `"needs": []` and no
`needs` are the same here. The library tells the two apart — `[]` is a push-up
that needs nothing — but a gym filter shows either everywhere, which is all the
difference would decide.

**It is a description, not a reference.** Plans and sessions store an exercise
by name, as they always have, and nothing on them points at this document. So
describing a name already used in a hundred sessions describes all hundred, and
deleting the description touches none of them — the name stays and reads as an
undescribed custom name again. A typed name in a picker is still a complete
answer without any of this.

**The name is the identity, and it cannot change.** The id is `exercise_` and a
hash of the name with case and spacing folded, so "landmine press" and
"Landmine  Press" are one exercise, a second create of the same name is refused by Cosmos
itself with no query in front of it, and a create retried after a lost response
cannot make a copy. Renaming would leave every session that used the old name
describing nothing; a different name is a different exercise.

#### `GET /gym/exercises`

`{ok: true, exercises: [...]}`, sorted by name. Empty is ordinary.

#### `POST /gym/exercises`

The record without `id`. **201** with `{ok, exercise}`.

**409 `exercise_exists`** for a name already described — also what a retried
create gets, so read the list rather than report it. Whether the name collides
with the *shipped* library is the client's to check. **409 `exercise_limit`** at
200.

#### `PUT /gym/exercises/{exerciseId}`

The whole record again, `name` included. The name has to be the one the id was
made from; a different one is a **400** saying so rather than a rename quietly
ignored. **200** with `{ok, exercise}`.

#### `DELETE /gym/exercises/{exerciseId}`

**200** `{ok, id, deleted: true}`. Nothing cascades; see above.

Both answer **404 `no_such_exercise`**.

### `POST /gym/workouts` — Start

```jsonc
{ "date": "2026-09-03", "week": 2, "dayIndex": 1 }
```

No `mesoId`: the server reads the user's current block and checks `week` and
`dayIndex` against its actual shape.

- **201** `{ok, resumed: false, workout}` — a new draft, opened with one entry
  per exercise the day plans and no sets against them. Seeding it here is what
  keeps Start one round trip instead of an entry POST per planned exercise, and
  it means the entry indexes a client logs against are the ones it was just
  handed. The **targets are not copied onto the session** — they stay on the
  block, which the client already holds, so there is no second place for them
  to be wrong after the plan is edited.
- **200** `{ok, resumed: true, workout}` — today's draft on this same cell was
  already open and comes back as it stands, everything already logged in it.
  **Not re-seeded**: it already has whatever the plan gave it when it was
  created, and seeding again would duplicate the planned exercises every time
  Start was tapped twice.
  This is Start tapped twice, or an app returning from the background.
- **409 `no_current_mesocycle`** — plan a block first.
- **409 `date_full`** — ten sessions on one date; a client that lost its id.
- **409 `mesocycle_deleted`** — the block was deleted, on another device,
  while Start was running. Nothing was written; re-read `/current`.

`workout` is the full session shape below.

#### A freestanding workout

```jsonc
{ "date": "2026-09-03", "freestanding": true, "exercises": ["Bench Press", "Barbell Row"] }
```

A workout in **no block**, for a lifter who does not train in blocks: no
effort ramping across weeks and no deload at the end. It is the same session
in every other respect. Sets, entries, swaps, edits, submit and delete all work
on it unchanged, by the same routes.

- No pointer is read, so it works for someone who has never planned a block
  and works the same for someone who has. `no_current_mesocycle` and
  `mesocycle_deleted` cannot happen here.
- `week` and `dayIndex` are **refused** alongside `freestanding: true`, and a
  block start still requires them. It is a flag rather than their absence so
  that a block client which dropped its week gets a 400, not a workout filed
  outside its block.
- `exercises` is optional: names to open the session with and no sets against
  them, the way a planned day seeds a block's. It is the client's to fill,
  usually from a day template it already holds (saved or built-in), and is at
  most 20 names with none repeated. It is refused on a block start, whose seed
  comes from the day's plan.
- Resume and suffix follow the same rule as a block start. A freestanding draft
  already open on this date comes back `resumed: true` and is not re-seeded.
  Anything else on the date, including a block's draft, means this is another
  workout, so it gets `_2`.

The session has `freestanding: true` and **no** `mesoId`, `week` or `dayIndex`.
Those keys are left off rather than sent as null. Submit plans nothing from it,
because there is no day to plan. It does still count toward recently used. No
block's counters move for it, and a block delete cannot reach it.

### `GET /gym/workouts/{sessionId}`

The workout detail screen, and how a client resyncs after a `409`.

```jsonc
{
  "ok": true,
  "workout": {
    "id": "session_2026-09-03",
    "mesoId": "01k4…",
    "week": 2, "dayIndex": 1, "status": "draft",
    "entries": [
      {
        "exerciseName": "Back squat",
        "sets": [{ "weightKg": 100, "reps": 5, "rpe": 7.5 }]
      }
    ],
    "totals": { "exerciseCount": 1, "setCount": 1, "volumeKg": 500, "avgRpe": 7.5 }
  }
}
```

The id is constructible: `session_` plus today's date resumes a draft directly,
with no "which block, which cell was I on" lookup in front of it. It only
exists once Start has created it.

An entry that was swapped in for another carries `swappedFrom`, naming the
exercise the plan asked for — `{ "exerciseName": "Leg Press", "swappedFrom":
"Squat", "sets": [...] }`. The key is absent on every other entry rather than
null, which is every entry written before swapping existed. See the swap route
below.

### `GET /gym/workouts?mesoId=`

History. Without `mesoId`, the current block. Same session summaries as
`/mesocycles/current`, newest first, grouped into weeks client-side off `week`.

Add `&include=entries` and every summary carries its `entries` — the same array
`/gym/workouts/{id}` returns, with the totals still flattened onto the summary
beside it:

```jsonc
{
  "ok": true,
  "mesoId": "01k4…",
  "sessions": [
    {
      "id": "session_2026-09-03",
      "week": 2, "dayIndex": 1, "status": "submitted",
      "exerciseCount": 1, "setCount": 1, "volumeKg": 500, "avgRpe": 7.5,
      "entries": [
        {
          "exerciseName": "Back squat",
          "sets": [{ "weightKg": 100, "reps": 5, "rpe": 7.5 }]
        }
      ]
    }
  ]
}
```

It costs the bytes and nothing else. This route reads `c.entries` whatever it
is asked for — volume and average RPE are derived rather than stored, so the
sets have to be walked to add them up — and `include` only decides whether they
are kept afterwards. The alternative, which is what the planner's Analytics
view used to do, is a round trip and a point read per session: up to
forty-eight of them, for sets this one query had already read.

It is opt-in rather than the default because the asymmetry runs one way only.
Keeping the sets is nearly free for the caller that needs them; sending them to
the block map, which draws a tick per cell, would put a session document per
cell on the wire for a screen that reads four numbers. `include` spelled as
anything but `entries` is a **400** rather than a silent fallback: a summary
that quietly arrived without its sets reads on a client as a block in which
nobody ever lifted anything.

The only caller is the chart. Nothing on a session's totals says which exercise
the volume came from, so a lift charted across a block cannot be drawn from the
block map alone — and that question is the whole reason this parameter exists.

### `GET /gym/workouts?from=&to=`

Every session logged between two dates, both days included, newest first:
freestanding sessions and sessions in any block, side by side. This is History
for a lifter who does not train in blocks. The block route above finds sessions
only by their block, so this is the only list that can see a freestanding one.

```jsonc
{
  "ok": true,
  "from": "2026-08-01",
  "to": "2026-09-03",
  "sessions": [
    { "id": "session_2026-09-03_2", "freestanding": true, "status": "submitted",
      "exerciseCount": 2, "setCount": 8, "volumeKg": 4200, "avgRpe": 8 },
    { "id": "session_2026-09-03", "mesoId": "01k4…", "week": 2, "dayIndex": 1,
      "status": "submitted", "exerciseCount": 3, "setCount": 15, "volumeKg": 8760, "avgRpe": 7.6 }
  ]
}
```

A session in a block carries its `mesoId`, `week` and `dayIndex`. A
freestanding one carries `freestanding: true` and none of the three.
`&include=entries` works as it does above.

Both dates are `YYYY-MM-DD` in the phone's timezone, which is the same date
Start files a workout under, and both are required. The range is at most **366
days**, so ask a year at a time. `mesoId` alongside a range is a **400** rather
than a filter: the two are different lists.

The filter is a range on the session id, which is `session_` and the date. That
makes it a range on Cosmos's system index on `id` next to the `/type` equality
the policy already covers, so nothing new is indexed.

### `POST /gym/workouts/{id}/entries` — the picker

```jsonc
{ "exerciseName": "Back squat", "expectedEntryCount": 0 }
```

`expectedEntryCount` is how many exercises the session had before the tap.
**200** `{ok, alreadyRecorded, entryIndex, entryCount, exerciseName}` —
`entryIndex` is what sets are logged against.

### `POST /gym/workouts/{id}/entries/move` — the drag handle

```jsonc
{ "from": 2, "to": 0, "exerciseName": "Barbell Row", "expectedEntryCount": 4 }
```

Moves one entry. **Array position is the order** — there is no separate
`order` field on an entry, on the plan, or anywhere else in this API. `entries`
comes back in the order it is meant to be read in, on every response that
carries it, and a client that wants to show or act on that order reads the
array as it stands rather than sorting by anything else. This is deliberate:
a second field asserting the same fact as the array's own position is a field
that can disagree with it, and the whole point of ordering entries is that
nothing downstream has to guess which one is authoritative.

`to` is where the entry ends up, not an entry it trades places with — the
entry at `from` is removed and then reinserted at `to`, the same convention
`Array.prototype.splice` and a standard `arrayMove` helper both use. A drag
handle's own before/after indices can be sent through unchanged.

`exerciseName` is what the caller believes is at `from`. It is never written —
only checked — and it is how a retry after a lost response is told apart from
a fresh drag, in place of an id the entry does not have:

- If `from` still holds that exercise, the move has not happened yet, and it
  is applied.
- If `from` does not but `to` already does, this exact move already landed —
  the lost-response case — and **200** `{ok, alreadyApplied: true, from, to,
  entryCount}` comes back with nothing written a second time.
- Otherwise the session changed some other way since the client's snapshot,
  and the call answers **409 `reorder_conflict`** rather than move the wrong
  entry. Re-read the workout and drag again from what it holds.

**200** `{ok, alreadyApplied: false, from, to, entryCount}` on a fresh move.

Unlike the hot-path writes below, this one reads the session before it writes
— a drag happens once a session, not thirty times, and the entry being moved
carries its sets with it. A guard that only checked a count, the way the hot
path does, could not tell a fresh move from a stale retry once the array has
already been rearranged once; reading first and replacing the document under
an ETag is what makes it safe to retry regardless, at the cost of an RU this
call can afford and the hot path cannot.

### `POST /gym/workouts/{id}/entries/swap` — the machine is taken

```jsonc
{ "entryIndex": 0, "exerciseName": "Squat", "expectedEntryCount": 5, "expectedSetCount": 2, "to": "Leg Press" }
```

Replaces one exercise with another without losing anything logged against it.
What it writes depends on whether the exercise was lifted:

- **Nothing logged** (`expectedSetCount: 0`) — the exercise is **replaced** in
  place. The slot keeps its position, so the substitute sits where the plan
  expects the original.
- **Sets logged** — those sets stay where they are, on the exercise they were
  lifted on, and the substitute is **inserted** straight after it. A swap never
  moves a set onto an exercise it was not done on: two lifts' numbers in one
  history is exactly what keeping variations apart is for.
- **Sets logged, `"withSets": true`** — the sets *were* done on `to`, and were
  logged under the wrong name: the planned curl was done on the cable because
  the dumbbells were taken, and nobody swapped before tapping. The exercise is
  **replaced** in place and its sets go with it, so their history lands on the
  exercise they were actually lifted on. The front end always sends it from a
  **finished workout** — there is nothing left to log, only a record to
  correct — and mid-workout when the user picks *Move sets too*, or swaps an
  exercise already swapped away from. Valid on either; optional and false when
  absent; anything but a JSON boolean is a 400 rather than a guess.

Every shape gives the substitute `swappedFrom`, naming the *original*
exercise — not the one it directly replaced, so a second swap still points at
the plan. That is what lets the front end carry the plan's set count across:
the leg press owes what the squat had left. Putting the original back in place
clears the field.

**200** `{ok, alreadyApplied, entryIndex, entryCount, replaced, exerciseName}`.
`entryIndex` is where the substitute now sits — the index to log its sets
against — and `replaced` says whether it took the original's place or went in
after it.

`exerciseName`, `expectedEntryCount` and `expectedSetCount` are the guard, and
none of them is written. The set count is in it because it is what decides the
shape: a set tapped a moment before the swap and still in flight would
otherwise land *after* an in-place replace — on the substitute, under a name it
was not lifted on. With the count stated, the swap that raced it is refused
instead. With `withSets` it is also what makes the swap move exactly the sets
the caller was looking at.

Read-then-replace under an ETag, like the move. A retry after a lost response
finds the substitute already in the slot, or already straight after the
original with one more entry than counted, and comes back `alreadyApplied`.
Anything else is **409 `entry_conflict`** — re-read and swap again. **409
`session_full`** is the one refusal a re-read does not fix: an insert into a
session already holding forty exercises.

### `POST /gym/workouts/{id}/sets` — the tap

```jsonc
{ "entryIndex": 0, "expectedSetCount": 2, "weightKg": 100, "reps": 5, "rpe": 7.5 }
```

`rpe` is optional (absent or `null`); when given it is 5–10 on a half step.
**200** `{ok, alreadyRecorded, entryIndex, setIndex, setCount}`.

**409 `no_such_entry`** means the entry index is not in the session — add the
exercise first.

### `PUT /gym/workouts/{id}/entries/{entryIndex}/sets/{setIndex}` — correcting a set

```jsonc
{ "exerciseName": "Squat", "expectedSetCount": 3, "weightKg": 102.5, "reps": 5, "rpe": 8 }
```

Rewrites one logged set in place — a mistyped weight, a miscounted rep — on a
draft or on a session submitted weeks ago alike. The values are bounded exactly
as a logged set's are. **200** `{ok, alreadyApplied, entryIndex, setIndex,
setCount}`.

In place rather than delete-and-relog, because the pair would move a corrected
first set to the bottom of its exercise, and order is read downstream.

`exerciseName` and `expectedSetCount` are the guard: they are the two things
that change what a set index points at — a drag on another device moves the
entry, a delete shifts the sets — so either one having changed is **409
`entry_conflict`** rather than an edit to the wrong set. A retry needs nothing
more: writing the same values twice is writing them once, so a set that
already holds them answers `alreadyApplied` and nothing is written.

**Nothing derived needs correcting afterwards.** Volume, average RPE and every
top set are summed from the sets whenever they are read — see the end of this
file — so the next read of the session, the block list or a chart already
reflects the edit.

### `DELETE /gym/workouts/{id}/entries/{entryIndex}/sets/{setIndex}?expectedSetCount=`

`expectedSetCount` is required, and for a reason: an unguarded remove-by-index
is the one operation here that a retry could turn into deleting a set the user
did do. **200** `{ok, alreadyRemoved, entryIndex, setCount}`.

### `DELETE /gym/workouts/{id}/entries/{i}?expectedEntryCount=&exerciseName=`

Takes an exercise back out of the session — the picker's undo. **200**
`{ok, alreadyRemoved, entryIndex, entryCount}`, and `alreadyRemoved` is success
in the same way `alreadyRecorded` is.

Both query values are required and together they are the guard. The count says
the client's copy is current; the name says which exercise it means, which an
index alone stops being able to say the moment anything is added or dragged. A
retry after a lost response finds one fewer entry with that exercise no longer
at that index, and comes back `alreadyRemoved` rather than removing a second
one.

**Only an entry with no sets can be removed.** An exercise that was lifted is a
logged workout, and nothing in this API destroys one as a side effect — the sets
come off one at a time through the guarded delete above, and what is left is the
thing that was added by mistake. An entry that still holds sets is a **409
`entry_not_empty`** with nothing written. That is also what the front end's own
rule follows from: the × on an exercise appears once its last set is gone.

**409 `entry_conflict`** is the other refusal — the session no longer matches
what the request described, and what disagrees may be the count or may be which
exercise sits at the index, so the answer points at a re-read rather than at a
number. Nothing was written.

Unlike the hot-path writes this reads the session first, for the same reason the
move does: the guard has to check a name rather than a count, and a filter
predicate carrying a name would be the user's own text inside a SQL literal.

### `POST /gym/workouts/{id}/submit`

Flips `draft` → `submitted`. One patch, idempotent, safe to retry.
**200** `{ok, id, status: "submitted", planned}`.

`planned` is the one thing this call does besides the flip: **a day that plans
nothing is planned from the first workout logged against it.** The exercises
that were actually lifted, in the order they were logged, each with the number
of sets they got — written onto `meso.days[dayIndex].plan`, so week two of that
day opens seeded with week one's session and the logging screen has a target set
count to show.

It is deliberately narrow. Only a day whose plan is *empty* is written, only
from entries that hold at least one set, and never on top of a plan someone
typed — the write carries a filter that applies solely while the day still
plans nothing, so a plan saved in the Plan tab while a session was open wins.
The submit itself has already landed before any of this runs and cannot be
undone by it; `planned` is false on essentially every submit after the first on
a given day.

A client that reloads the block after submitting does not need to read the field
at all — the day's new plan is on `/mesocycles/current` like any other.

Submit also puts the exercises the workout **lifted** — entries with at least
one set, in the order they were logged — at the front of the user's recently
used list. On submit rather than on the set-tap, so the hot path stays one patch;
"recent" only has to be as fresh as the last finished workout. Like the plan, it
runs after the submit has landed and a failure in it is logged, not answered.

### Favourites and recently used

Two lists of exercise names on one document per user, `preferences_{objectId}`:
`favorites`, the ones the user starred, in the order they were starred; and
`recent`, the exercises of the last few finished workouts, most recent first, at
most 20. Names, as every reference to an exercise is — so a favourite covers the
exercise's whole history, built-in or the user's own, and survives its
description being deleted.

A document of their own rather than fields on the `user_` pointer, because the
pointer is replaced wholesale every time the current block changes and would
wipe them. Nothing reads them by route: they ride along on `GET
/gym/mesocycles/current` and `GET /gym/mesocycles`. `recent` has no route at
all — Submit writes it.

#### `PUT /gym/favorites`

```jsonc
{ "favorites": ["Bench Press", "Landmine Press"] }
```

The whole list, `[]` to clear it — a missing field is a 400 rather than an
empty list, so a malformed body cannot clear every star. At most 100, no name
twice. **200** `{ok, favorites}`. Two devices starring at once means one of
the two stars is lost; it is a preference, to tap again, and not worth a lock.

### Gyms

Where the user trains, and the kit each place has: the phone's picker and swap
sheet filter to the gym you say you are at, showing only what can be done with
what is there. An exercise can be done at a gym when the gym `has` everything
the exercise `needs`, matched by spelling against the library's `kit` list —
see `gym/README.md`. Stored as `gyms` on the same preferences document, and
riding along on both block reads.

Which gym you are standing in is **not** stored. It is a fact about the phone
at that moment rather than about the account, so the phone keeps it, and a
planner browsing at a desk keeps its own.

#### `PUT /gym/gyms`

```jsonc
{
  "gyms": [
    { "name": "Home", "has": ["Barbell", "Rack", "Bench", "Incline Bench", "Dumbbells", "Pull-up Bar"] },
    { "name": "Hotel", "has": ["Dumbbells", "Bench", "Cable Station"] }
  ]
}
```

The whole list, `[]` to clear it, and required for the reason `favorites` is.
At most 10 gyms; a name is up to 40 characters and unique ignoring case,
because it is what the phone remembers you by; `has` is required, up to 100
words, none twice. An empty `has` is allowed — somewhere with nothing in it is
somewhere only bodyweight work can be done. The words are not checked against
the library, for the reason muscles are not. **200** `{ok, gyms}`.

### Your own swaps

For an exercise, what *you* go to when it is taken, best first. The swap sheet
lists these above the library's own `alternatives` and above everything it
works out for itself. Names on both sides, as every reference to an exercise
is, so they cover shipped exercises, described ones and names only ever typed.
Stored as `swaps` on the preferences document and riding along on both block
reads.

#### `PUT /gym/swaps`

```jsonc
{ "swaps": [{ "exerciseName": "Squat", "to": ["Hack Squat", "Leg Press"] }] }
```

The whole set, `[]` to clear it, required as above. At most 100 exercises,
each once ignoring case, each with one to five names in `to`, none of them the
exercise itself. An exercise with no swaps of your own is left out of the list
rather than sent with an empty `to`, which is refused. **200** `{ok, swaps}`.

Nothing here performs a swap — that is `POST …/entries/swap`, which writes a
session. This is only what the sheet offers first.

### The lifter's profile

What a coach reading the log should know about the person that no session
records: how long they have trained, what they weigh, what the block is for,
and what hurts. It exists for one reader — the coaching export gymbro writes,
which pre-fills its *Goals and context* section from it — and lives as
`profile` on the same `preferences_{objectId}` document, for the same reason
the lists do: nothing else rewrites that document wholesale, so each field is
patched alone. It rides along on `GET /gym/mesocycles` as `{}` until saved.

#### `PUT /gym/profile`

```jsonc
{
  "experience": "intermediate",   // "beginner" | "intermediate" | "advanced", or null
  "bodyweightKg": 82,             // 20–400, or null
  "goal": "Add 10 kg to the squat without the knee flaring up",   // up to 400 characters
  "injuries": "Left knee: no deep leg press"                       // up to 400 characters
}
```

Every field is optional, and the body **replaces the whole profile**: a field
left off, sent as null or sent blank is cleared. Whole rather than a patch
because the form holds all four fields, so the request is its own retry.
`experience` is a closed vocabulary so a screen can offer it as chips and a
reader can rely on the spelling; `bodyweightKg` is a number, never a string,
because a string would be a unit nobody can check. **200** `{ok, profile}`,
unknown fields left off.

### `DELETE /gym/workouts/{id}`

Removes a workout — the answer to the duplicate a cell can now collect.
**200** `{ok, id, deleted: true}`.

---

## Deliberately absent

- **`GET /exercises`** — see above; the shipped library is a CDN file. What
  *is* here is `/gym/exercises`, the user's own descriptions, which a client
  merges into it.
- **Renaming a custom exercise.** The name is what plans and sessions hold; see
  Custom exercises.
- **The gym you are at.** The saved gyms are on the account; which one you are
  standing in is the phone's, for the reason under Gyms.
- **Load on a logged set.** A set is a weight, reps and an RPE. What the weight
  *means* — per hand, added to bodyweight, assistance — is the exercise's
  `load` in the library, read by the clients, so a set logged before an
  exercise was described means what the description says now, the way its
  group and muscles do.
- **Copying a block.** There is no copy route and does not need to be one:
  `POST /gym/mesocycles` already takes a name, a week count and day labels, so
  copying is the client sending back the shape it is looking at. The new block
  becomes current in the same transaction, which is what copying one is for.
- **Undoing a block delete.** Nothing here is soft-deleted, so there is nothing
  to undo with. The count on the list is what makes the confirmation
  answerable, and the confirmation is the whole safety mechanism.
- **Removing an exercise that was lifted.** An entry with sets against it
  cannot be deleted, and no call takes its sets with it. Removing the exercise
  is the undo for picking the wrong one, not a way to discard a workout; the
  sets come off one at a time first, each through its own guarded delete.
- **A route that applies a template to a day.** See above: it is a copy into
  the Plan tab's draft, which the block's own PATCH then saves.
- **The rest of the design's open questions** — deload flags, warm-up marking,
  a rest timer. Day templates were one of these and are now two things: the
  `plan` on a day, and the saved templates that fill one in. The others are
  still free to add to the stored shape when they are decided, and none is
  assumed here.
- **Enforcing a plan.** Nothing checks a logged set against what the day
  prescribed. A seeded session is an ordinary session whose entries happen to be
  there already; what is logged is what was lifted, and an exercise can be added
  or left empty regardless of the plan.

---

## Error codes

| Status | `error` | Meaning |
| --- | --- | --- |
| 400 | `invalid_json`, `invalid_request` | The body, or a route or query value. `message` names the field, what arrived and what was expected. |
| 401 | *(empty body)* | Easy Auth turned the token away — none, expired, or for another audience. Sign in again. |
| 401 | `not_signed_in` | No validated principal reached the code. With the gate on this is `func start` without `GYM_LOCAL_OBJECT_ID`, or Easy Auth switched off. |
| 404 | `no_such_workout`, `no_such_mesocycle`, `no_such_template`, `no_such_exercise` | Not in this user's log. |
| 409 | `count_mismatch` | Stale client state. Carries `expected` and `actual`; re-read and retry. Nothing was written. |
| 409 | `no_such_entry` | The entry index is not in the session. |
| 409 | `entry_not_empty` | The exercise still holds logged sets. Delete those first. |
| 409 | `entry_conflict` | The session does not match the guard of a removal, a swap or a set edit. Re-read and try again. |
| 409 | `session_full` | A swap would insert a 41st exercise. Nothing was written. |
| 409 | `no_current_mesocycle`, `date_full`, `mesocycle_deleted` | See Start, above. A freestanding start can only get `date_full`. |
| 409 | `template_limit` | 50 saved day templates. Delete one to save another. |
| 409 | `exercise_exists` | A custom exercise with that name (ignoring case and spacing) is already described. Also what a retried create gets. |
| 409 | `exercise_limit` | 200 custom exercises. Delete one to describe another. |
| 500 | `unreadable_document`, `dangling_mesocycle` | A stored document does not match what the code writes. Not retryable. |
| 502 | `storage_error` | Cosmos refused. `message` carries the hint for which cause. |
| 503 | `timed_out` | Over the ten second budget. Every write here is safe to retry — creating a block or a template when it is sent with an `id`. |

---

## Volume and RPE are derived

They are never stored — they are summed from the sets on the way out, which is
why the session list reads the entries arrays. A block is at most 48 documents
of about 2 KB in one partition, so it is tens of RU. The day History feels slow
is the day a stored `totals` field is worth its backfill; nothing about the wire
shape changes then.
