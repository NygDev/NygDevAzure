# gym/

The gym logger's shipped content — the part of the app that is the same for
every user and changes when the code changes, rather than when the user trains.

## `exercises.json`

The exercise picker's built-in library. It is deliberately **not** in Cosmos:
`db/gym` holds what the user wrote, not what shipped with the app, and a list
identical for every user would be paid for on every read of every account.

Terraform uploads it to the CDN storage account beside the running dashboard
blob (`terraform/cdn.tf`), where it is anonymous-read and fetched directly by
the front end — one request, cached hard, no function invocation and no token.
The `gym_exercise_library_url` output is the URL.

Custom exercise names are not in here and never will be: they are the user's,
so they post inline with the entry and live on the session document. A user can
describe their own in this file's shape — every field below — through
`/gym/exercises` (see `apifunctionapp/Gym/README.md`), and the front ends merge
those into this list, so a custom exercise counts toward gymbro's tally and
shows in the swap sheet, the gym filter and the exercise's page like a shipped
one.

An exercise is `{name, equipment}` and, optionally, the fields below. Every
one of them is optional and absent reads as unknown, so a library without
some of them — an older cached copy, a custom exercise described in a hurry —
still works and simply says less.

| Field | What it says | Example |
| --- | --- | --- |
| `equipment` | The kind of thing it is loaded with — one of the five words in the top-level `equipment` list. The chip under its name, and the picker's filter | `Bar`, `Dumbbell`, `Machine` |
| `needs` | Everything it takes, from the `kit` list — what a gym has to own for it to be done there. `[]` is nothing at all | `Bench Press` → `["Barbell", "Bench", "Rack"]` |
| `load` | What the weight logged on it means, written only where the `equipment` gets it wrong | `Goblet Squat` → `total` |
| `perSide` | One side at a time: the weight is one side's and the reps are each side's | `Dumbbell Row` |
| `variationOf` | The same movement, done another way. Names the family's root — the "regular" one | `Preacher Curl` → `Bicep Curl` |
| `pattern` | The job the movement does, so different exercises can stand in for each other | `horizontal-push`, `hinge`, `curl` |
| `muscles` | What it trains, main muscle first, one to three of them | `Chin-up` → `["Lats", "Biceps", "Upper Back"]` |
| `group` | The muscle group it is planned against — one of gymbro's eight | `Chest`, `Posterior`, `Core` |
| `alternatives` | Hand-picked stand-ins for when it is taken, best first | `Squat` → `["Hack Squat", "Leg Press", …]` |
| `cues` | Two to four things to think about while doing it | `"Bar over the middle of your foot, shins close to it"` |

### What it takes, and where you train

`equipment` and `needs` answer different questions, which is why there are
two. `equipment` is the category — a bar, dumbbells, a cable, a machine, your
body — and it is what the chip under a name says and what the picker's filter
chips choose between: "what can I do with the dumbbells that are free". `needs`
is the inventory: a bench press is a `Bar` exercise that needs a barbell, a
bench *and* a rack, and that is the difference between a gym that can do it and
one that cannot.

The vocabulary is the top-level `kit`, grouped the way the screen that ticks it
off shows it — free weights, benches and racks, bars and small kit, cables,
machines. It is closed the way `muscles` is: a gym says what it `has` in these
same words, and an exercise can be done there when the gym has everything it
`needs`, matched by spelling. So:

- **`needs` is the setup the name means.** Variations are exercises of their
  own (see below), so `Bench Press` is the barbell one in a rack and `Dumbbell
  Bench Press` is the other one; neither has to list the ways it might be
  improvised.
- **It is the minimum, not the ideal.** A dumbbell shoulder press can be done
  standing, so it needs dumbbells and no bench. A step-up needs a bench because
  something has to be stepped up on.
- **A machine is named the way the gym floor names it.** Where the machine *is*
  the exercise — `Leg Press`, `Hack Squat`, `Pec Deck` — the kit item shares the
  exercise's name, and the leg press calf raise needs a `Leg Press`. A reverse
  pec deck needs a `Pec Deck`; an assisted dip needs the `Assisted Pull-up
  Machine`, which is one machine with two uses.
- **One item can stand for two benches.** An adjustable bench is ticked as both
  `Bench` and `Incline Bench`; a bench-press station is a `Bench` and a `Rack`.
- **`[]` and absent are different.** `[]` is a push-up — it can be done
  anywhere. Absent is an exercise nobody has described, which a gym filter
  cannot rule out and so always shows.
- **Some kit is for your own exercises.** `Kettlebells` and `Bands` are needed
  by nothing shipped; they are there so a custom kettlebell swing and a gym
  that has kettlebells spell it the same way. A custom exercise may also name
  kit this list does not have — a sled — and the front ends add it to the list
  a gym is ticked from, as they add custom `equipment` to the filter chips.

Gyms themselves are the user's, so they are not here: they are `gyms` on the
user's preferences, `{name, has}` each, written by `PUT /gym/gyms`. The phone's
picker and swap sheet filter to the gym you say you are at.

### How the weight is logged

The number on a logged set is a kilogram figure and nothing else; what it
*means* depends on the exercise, and the coaching export, the logger's weight
stepper and every reader of a top set need to know which:

| `load` | The logged weight is… | Usual for |
| --- | --- | --- |
| `total` | everything moved: bar and plates, a stack's pin, one dumbbell held in both hands | `Bar`, `Cable`, `Machine` |
| `per-hand` | one of two: a dumbbell in each hand, or a cable on each side | `Dumbbell` |
| `added` | on top of bodyweight — a plate on a belt; 0 is bodyweight alone | `Bodyweight` |
| `assisted` | taken *off* bodyweight by a counterweight, so less is harder | — |

`load` is written only where the category's usual is wrong — `Goblet Squat` and
`Dumbbell Pullover` hold one dumbbell, so they are `total`; `Cable Fly` pulls a
stack on each side, so it is `per-hand`; the two assisted machines are
`assisted`. Everything else reads its load off `equipment`, and so does a custom
exercise that does not say, which keeps the rule the coaching export has always
used for dumbbells.

`perSide: true` is separate because it is about the reps rather than the weight:
a Bulgarian split squat holds a dumbbell in each hand (`per-hand`) *and* is done
one leg at a time, so its ten reps are ten on each leg. It is only ever `true`
and absent otherwise.

### Alternatives

`alternatives` is what to do when this one is taken — a short list, best first,
picked by hand, of exercises that do its job on *different* kit where one
exists, because the reason to swap is usually that the kit is in use. A
squat's are the hack squat, the leg press, the Smith machine and a goblet
squat, and not the front squat, which needs the same rack.

The swap sheet lists them after the user's own swaps for the exercise (`swaps`
on the account, `PUT /gym/swaps`) and before what it works out for itself — the
exercise's variations, then others with its `pattern`, then whatever trains the
same `muscles`, ranked by overlap with the main muscle on each side counting
most and shown with the muscles they share. So a curl's same-muscle
suggestions are a chin-up and a close-grip pulldown, *Biceps*. `group` is
deliberately not what that tier uses: it is a planning bucket, and Arms holding
biceps and triceps both made a triceps pushdown a curl's "same muscle group".
It is only the fallback for a library too old to carry `muscles`.

Every name in `alternatives` is in this file, none is the exercise itself, and
there are at most four. An exercise with no good stand-in in the library — the
hip abduction machine — has none, and the worked-out tiers speak for it.

### Cues

`cues` is two to four short instructions shown on the exercise's page: what to
set up and what to think about mid-set, not a tutorial. They are written as an
instruction to the person lifting, under seventy-odd characters so a phone
shows each on a line or two, and with no full stop.

`muscles` is a short list on purpose — what the exercise is *for*, not every
muscle that works during it — and its vocabulary is a closed one: Chest, Front
Delts, Side Delts, Rear Delts, Triceps, Biceps, Forearms, Lats, Upper Back,
Lower Back, Quads, Glutes, Hamstrings, Calves, Abs. A name spelled differently
is a muscle that matches nothing.

The logger bundles a copy of this file as its offline fallback
(`sites/gym/src/lib/exercises.json` in nygdevweb), because a gym with no signal
is when a picker — and a swap sheet — can least afford to be empty. It is a
byte-for-byte copy rather than a transcription, so keeping the two in step is
copying the file, and `diff` says whether they are.

### Variations are exercises, not an attribute of one

A preacher curl is **its own exercise, linked to a parent**, rather than a
`variant: "preacher"` on a bicep curl. The reasons are the history it has to
produce:

- **Progress and top sets are tracked per variation.** Thirty kilos on a
  preacher bench and thirty standing are not the same lift; a chart that mixed
  them would show progress whenever you switched to the easier one. Keeping the
  names apart is what keeps gymbro's top-set chart honest.
- **What a variation counts toward is derived, not stored.** "Sets of arms this
  week" counts preacher curls through `group`, and a family rollup ("all
  curls") is a `variationOf` lookup away whenever a screen wants one.
- **Nothing on the wire changes.** A session entry is a name, and a variation
  is a name, so every session, plan and template ever written is still valid
  and nothing needs a migration.

Three rules keep the links useful:

- **Names are unique.** Equipment used to tell the two bench presses apart,
  but an entry stores only a name, so both were one exercise in history. The
  dumbbell one is now `Dumbbell Bench Press`; old sessions that say `Bench
  Press` read as the barbell lift, which is what the picker already showed them
  as.
- **Families are one level deep.** `variationOf` names a root, never another
  variation, and a variation shares its root's `group`.
- **A family is the same movement.** `Romanian Deadlift` has a `hinge` pattern
  like `Deadlift`, but it is a lift of its own with its own variations, not a
  deadlift done differently. The pattern is what still offers one for the
  other.

## `templates.json`

The built-in **day templates** — named plans like Push or Lower A that the Plan
tab drops into a day of a block. Same argument as the file above, and the same
treatment: identical for every user, so it is a blob rather than a route, and
`gym_template_library_url` is the URL.

A template is `{id, name, plan}` and `plan` is exactly a day's:
`[{exerciseName, sets}]`. Sets only — no target weight and no target reps, for
the reason the API's README gives at length.

Two rules to keep when editing it:

- **Every `exerciseName` should be in `exercises.json`.** Nothing enforces it —
  a name that is not in the library is legal and simply shows as "Custom" — but
  a built-in template pointing at an exercise the built-in picker does not have
  is a loose end, not a feature.
- **Ids are `builtin_…` and are not reused.** The prefix is how the front end
  tells a shipped template from one the user saved (`template_…`, minted by the
  API), and it is what decides whether a row can be deleted.

The timed templates — `Full Body` and `Upper Body`, each at `30 min`, `60 min`
and `90 min` — are sized by working sets, since sets are all a plan can say:
about two and a half minutes a set with its rest, and the remainder of the hour
or half hour left for warming up. That is ten, twenty and thirty sets. The
minutes are only in the name, so change the sets and the name stops being true.
`Upper Body` has no legs in it, and no hinge either: a Romanian Deadlift is a
leg day's exercise however much of it the back does.

The user's *own* saved templates are not here and cannot be: they are per
account, so they are `type = "template"` documents in `db/gym`, alongside that
user's blocks and sessions. Applying either kind copies the exercises into the
block, so editing this file changes what a new day can be filled with and never
touches a day somebody already filled.

The API the front end calls for everything else is documented in
`apifunctionapp/Gym/README.md`.

Editing it is a `terraform apply` — the blob's `content_md5` changes, and the
provider reuploads. Bumping `version` is not load-bearing; it is there so a
cached copy can say which one it is.

What is uploaded is a gzipped copy, served with `Content-Encoding: gzip` (about
an eighth of the bytes; browsers decode it before the page sees it). The apply
workflow makes it into `gym/dist/` with `gzip -n`; a `terraform plan` run by
hand needs the same step first — the command is in the comment above the
blobs in `terraform/cdn.tf`. These files stay the source of truth.
