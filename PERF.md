# API tail latency, December 2026

What was done to the p95 and p99 of the API's hot reads, what it gained, what did not work, and what
is waiting for a decision. How to measure it again is in [perf/README.md](perf/README.md), under
"Load test and contract lock".

**No answer changed.** 1,782 answers (status, body and the headers a client acts on, for the owner, a
member, nobody, and bad input) were recorded from the code before these changes and compared after, at
rest and under load. Six had moved since the recording (the
overview, the history, the wishlist sources and three about playlists); the old build, asked at the same
moment, had moved to the same answers. `/storage` was
compared by status and headers only, because its body reports a measurement still running.

## Results

Times are milliseconds. Library of 10,000 songs, a published build, k6 at a fixed arrival rate, one
12-core machine, the build before and the build after taking turns. "Noise" is the p99 difference
between two copies of the *same* build, measured the same way. "All together" is all 29 endpoints
asked at once, each at a fifth of its own rate. There were no wrong statuses in these runs.

| Endpoint | p95 alone | p99 alone | Change | Noise | p99 all together | Change |
|---|---|---|---|---|---|---|
| stream | 2.0 → 1.8 | 3.6 → 3.0 | -19% | -6% | 19.2 → 8.9 | -55% |
| stream-wav | 122 → 129 | 123 → 135 | -6% | overloaded | 389 → 180 | +1% |
| cover-warm | 1.9 → 1.5 | 3.3 → 3.1 | -9% | -4% | 90.8 → 89.1 | +9% |
| cover-cold | 78.9 → 76.1 | 81.8 → 79.8 | -1% | -3% | 123 → 92.7 | -24% |
| cover-none | 2.5 → 2.1 | 3.7 → 3.2 | -12% | -2% | 21.5 → 10.3 | -51% |
| artist-image | 2.1 → 1.9 | 3.4 → 3.2 | -10% | +9% | 18.5 → 8.8 | -52% |
| artist-images | 2.9 → 2.9 | 4.3 → 4.0 | -3% | -22% | 25.1 → 9.3 | -63% |
| songs | 14.9 → 5.2 | 16.2 → 5.6 | -64% | +0% | 50.5 → 16.8 | -64% |
| songs-unchanged | 13.2 → 3.5 | 14.4 → 4.3 | -70% | -1% | 52.9 → 14.9 | -72% |
| albums | 13.7 → 3.8 | 14.7 → 4.5 | -70% | +1% | 43.2 → 14.2 | -67% |
| albums-unchanged | 13.6 → 3.5 | 15.8 → 4.3 | -73% | -21% | 43.5 → 15.5 | -64% |
| album-detail | 1.8 → 1.6 | 3.2 → 2.8 | -12% | -20% | 15.6 → 5.8 | -60% |
| song-detail | 6.9 → 4.2 | 7.6 → 4.7 | -39% | -5% | 32.6 → 12.3 | -60% |
| lyrics | 2.7 → 1.7 | 4.2 → 3.1 | -23% | -3% | 19.3 → 9.4 | -52% |
| video-info | 2.2 → 1.8 | 3.6 → 3.1 | -9% | -12% | 17.4 → 7.1 | -61% |
| provenance | 4.1 → 3.0 | 4.7 → 4.1 | -14% | +0% | 26.9 → 11.9 | -56% |
| radio | 70.9 → 20.8 | 81.6 → 23.6 | -71% | -9% | 124 → 35.2 | -72% |
| playlist | 8.1 → 8.0 | 10.3 → 9.3 | -10% | -10% | 34.3 → 18.0 | -43% |
| playlists | 13.6 → 1.6 | 15.2 → 3.1 | -80% | -10% | 51.2 → 5.7 | -89% |
| me | 0.5 → 0.5 | 0.6 → 0.6 | -11% | -15% | 13.4 → 5.6 | -56% |
| settings | 0.5 → 0.5 | 0.6 → 0.6 | -14% | -5% | 12.7 → 4.0 | -62% |
| conversations | 1.7 → 1.5 | 2.9 → 2.6 | -11% | -3% | 19.6 → 8.5 | -57% |
| playback | 0.5 → 0.5 | 0.7 → 0.6 | -14% | -8% | 13.2 → 5.5 | -58% |
| library-availability | 0.5 → 0.5 | 0.6 → 0.6 | +1% | +4% | 12.8 → 5.4 | -55% |
| decision-counts | 2.7 → 2.0 | 3.9 → 3.2 | -18% | +20% | 24.1 → 8.5 | -65% |
| quality-progress | 0.5 → 0.5 | 0.7 → 0.7 | -1% | -1% | 11.2 → 4.3 | -56% |
| overview | 18.1 → 1.6 | 19.4 → 2.8 | -86% | -37% | 69.7 → 9.4 | -86% |
| stats | 15.0 → 1.5 | 16.5 → 2.7 | -82% | -21% | 47.4 → 8.5 | -81% |
| storage | 0.6 → 0.6 | 0.7 → 0.8 | +9% | +13% | 11.8 → 3.8 | -73% |

Changes are the median over the rounds, so they can differ a little from the two times beside them.
Read a single-digit change as "the same".

**These are the times with nobody writing to the database.** With five commits a second (a load
chosen as a bad case), the times were:

| Endpoint | p50 | p99 | p99 change |
|---|---|---|---|
| radio | 48.4 → 13.3 | 94.1 → 28.6 | -70% |
| stats | 12.8 → 1.3 | 18.5 → 15.0 | -31% |
| albums-unchanged | 12.0 → 3.0 | 14.6 → 13.2 | -15% |
| songs | 13.3 → 11.9 | 17.4 → 17.8 | -13% |
| overview | 16.4 → 1.4 | 20.2 → 19.8 | -7% |
| playlists | 11.4 → 1.3 | 15.0 → 14.7 | -4% |

So the snapshot fixes below take the tail away between writes and leave it as it was during them.

Production, read once at a quiet hour, wrote about 0.4 times a second. An answer there is reused for
about 2.6 seconds on average, so these fixes help requests that come close together (a page loading,
several people, a poll), and do little for one that comes minutes after the last. Radio, the warm
connections and the prepared statements do not depend on it.

## Where the time went

| Endpoint | Biggest item in its trace |
|---|---|
| stream-wav | ffprobe and ffmpeg, about half a CPU second per new song |
| cover-cold | decoding and resizing one picture; bytes would change with another encoder |
| radio | reading 10,000 rows from Postgres and making objects of them, for 20 song ids |
| songs, albums, and their 304s | hashing the version of every song to learn that nothing changed |
| overview, stats, playlists | scanning or joining the library for a handful of numbers |
| song-detail, lyrics, provenance, decision-counts | Postgres planning small statements again on each request |
| **any, after a quiet spell** | **opening a database connection** |

The last one is likely a large part of production's tail. Over a week there, a new connection took 33 ms at the median,
4.1 s at p95 and 9.5 s at p99, and about 1,900 were opened a day, because the pool closed every idle
one. No test on a fast, quiet machine shows it.

## Kept

A prediction was written down before measuring for only one change, the song-detail one under "Tried
and taken out". These five were picked from the trace without a number written first, so there is no
predicted gain to compare with.

| Fix | What it removes | Measured p99 |
|---|---|---|
| Keep 16 connections open (`DatabaseConnections`) | Opening connections after a quiet spell | First requests after a pause: 38.6 → 20.1 ms (-48%), where connecting is cheap. The production gain is not measured |
| Skip hashing the library while Postgres's snapshot stands (`LibraryChangeStamp`) | About 28 ms of Postgres CPU per request | 63 to 75% lower on all four |
| Keep overview, stats and playlists while the snapshot stands (`SnapshotCache`) | The scans and joins, for a repeat by the same caller with no write between | 81 to 85% lower |
| Radio reads the library `/songs` already holds (`RadioEndpoints`) | A second read of the whole library | 80 → 24 ms (-69%) |
| Keep 100 statements prepared per connection (`DatabaseConnections`) | Planning the same statement again | 7 to 46% lower: song-detail 8.6 → 5.0, lyrics 5.2 → 3.3 |

Why the snapshot is safe: `pg_current_snapshot()` moves whenever a transaction that wrote anything
ends, in any table. While it is the same, every row reads the same, so nobody has to remember to
invalidate anything and no answer is ever a moment old. Tests cover a write that is open during the
read, one that lands in the middle of it, and one account never getting another's answer.

What they cost: 16 idle connections (a few megabytes each in Postgres), prepared statements in each,
and two short columns more per song in the library the API already keeps in memory.

## Tried and taken out

| Tried | Predicted | Measured | Why it went |
|---|---|---|---|
| Remember which files have no picture, so their cover 404 does not open them again | Not written down | -2%, with 50 ms added to every file open | It only helps a song asked for twice, and forgets at every deploy |
| Read only the used columns in song-detail | 10 → 8 ms | 7.6 → 6.8 ms (-10%) | Inside the noise, and a field added to the answer later would silently be null |

## Waiting for a decision

None of these were made. Gains are estimates unless they say otherwise. Biggest first.

| Change | Expected gain | Why it needs a decision |
|---|---|---|
| Reserve CPU and disk for Postgres and the API on the production host | Possibly much of the remaining production tail. A connection that takes 4 s suggests a starved host; that cause is inferred, not confirmed | Infrastructure |
| Store "no picture" on the song when it is indexed | Production's cover 404s, 3% of covers: about 1 s → 10 ms | Migration, and a re-index to fill it |
| One version counter per library, kept by a trigger, in place of hashing every row | songs and albums during writes: 18 → 6 ms | Migration; every song write then also updates that one row |
| Keep the overview's and stats' counts in a table | During writes: 20 → 3 ms | Migration and more work per write |
| Limit the pool to about 60 connections | No faster. A burst can now take all 100 Postgres allows, which happened once in testing and locked other clients out | Requests would wait instead |
| Make covers in the background after a scan | cover-cold 80 → 3 ms for songs never shown before | Background CPU and disk for covers nobody may open |
| Shared cache, read replicas, multi-region | About nothing: one API process, answers that differ per account, and a database that is mostly idle | Not recommended |
| Edge caching | About nothing for the API; covers are already cached by the browser, and they are private | Not recommended |
| HTTP/3 and TLS resumption at the edge | Not measurable here; helps phones on poor networks, not these numbers | Infrastructure |
| Load shedding, hedged requests | None needed at this load | Not recommended |

## API changes that would help more

Not made, because they change answers.

- **`GET /songs` sends 15 MB of JSON** (uncompressed, 10,000 songs) after any change to one song.
  `?since=<version>` returning only what changed would make that a few kilobytes. Biggest by far.
- Let `GET /songs` take a list of fields, for screens that need only some of them.
- Name a cover by its picture, not its song, so the songs of an album share one download.
- Leave the audio fingerprint out of `enrichment-detail` unless asked for.
- Page `GET /api/albums`, or stream it, for libraries much larger than this one.
