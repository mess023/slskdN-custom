# Wishlist & Search Guide

## Overview

The Wishlist feature lets you save searches that run automatically on a schedule. Each wishlist item tracks its search history, visible hits, hidden locked hits, filtered hits, and downloads. This guide covers how to use wishlist features effectively.

## Wishlist Items

Each wishlist item has the following properties:

- **Search Text**: The search query (same format as the Search page)
- **Filter**: Optional filename/path, extension, or metadata filter (for example `flac`, `flac OR mp3`, `mp3 minbr:320`, `mp3 minbr:320 OR aac minbr:256 OR m4a minbr:256`, or `flac -"Inner Space Vol. 2"`)
- **Enabled**: When enabled, the item is searched automatically on each scheduler cycle
- **Auto-download**: When enabled, best-matching files are downloaded automatically
- **Max Results**: Maximum number of responses to accept per search
- **Max Downloads**: Auto-disable after N successful downloads (leave blank for one-shot behavior)

## Auto-Disable Behavior

When auto-download is enabled:

- **Default (Max Downloads blank)**: The item is disabled after the first successful download. This is "one-shot" behavior — useful for finding a specific track.
- **Max Downloads set (e.g., 5)**: The item stays enabled until that many downloads have succeeded. Useful for multi-part releases where each search finds one piece.
- **Album or discography mode**: The item is disabled after its one complete folder was queued (see below).

A track item (neither album nor discography mode) counts downloads that have **succeeded**, not downloads that
were queued:

- While its download is under way the item stays enabled but is not searched, and "search now" does not queue a
  second copy.
- When the download has come in, the item is disabled at the next scheduler cycle.
- When the download fails, the item follows it up itself, at its next turn in the scheduler cycle:
  1. The download request is closed as failed and the item queues the **next best result of the same search**,
     in the same ranking order and leaving out the peer that failed. No new search goes out. This repeats, one
     result per cycle, until a download succeeds or no result is left.
  2. When no result is left, the item **repeats its search once** and walks down those results the same way.
  3. When those are used up as well, the item is **switched off**. Switching it back on, or changing its search
     text or filter, allows one more repeat.

  A download that a restart cut short is not counted against its source: the same result is queued again.
  "Search now" always searches the network and does not use up the repeat.

Automatic replacement (`auto_replace`) leaves the downloads of a track item alone, so the next source is always the
item's own next result, never one from a search of its own. Automatic retry (`auto_retry`) restarts them at the same
peer only, as for any download: a timeout once, an unavailable peer for two hours (see *Failed downloads* in
[config.md](config.md)). The moment a download is given up on and removed from the downloads list, the item takes its
next result; it does not wait for the next wishlist cycle. A download you cancel yourself is not followed by another
source: the item is switched off instead. A download of a track item that waits in a peer's queue for longer than
`auto_replace.queue_timeout_hours` (2 hours by default) is cancelled by the item and then counts as failed. The item
looks at its waiting downloads once per wishlist cycle (hourly by default), so with the default timeout this happens
between 2 and 3 hours after the peer queued the file. A download marked "keep waiting" in the downloads list is not
cancelled: past the timeout the item queues the next result of its last search next to it, under the same request,
and keeps whichever comes in first. When no result is left, the download keeps waiting; the item does not search again
for it. Album and discography items do not follow up their downloads this way. When a failed download is neither given
up on nor restarted (automatic retry was switched off meanwhile), the item gives up on it once its last attempt ended
two hours plus 30 minutes ago, or two hours plus twice `auto_retry.retry_delay_seconds + auto_retry.check_interval_seconds`
when that is longer.

An item that was disabled by an older version after a download that never arrived is not picked up by itself:
enable it again and it follows the rules above.

## Album and Discography Mode

The last word of the search text (case-insensitive, punctuation around it ignored) picks how much one item downloads.
It needs at least one other word in front of it; `album` alone is an ordinary search.

| Search text ends with | Soulseek is searched for | Auto-download takes |
|---|---|---|
| anything else | the text as typed | at most `wishlist.max_downloads` / Max Downloads files |
| `album` (`Artist Title album`) | the text without `album` (`Artist Title`) | the complete best album folder: one user, one folder |
| `discography` (`Artist discography`) | the text as typed, `discography` included | the complete best discography folder: one user, the first folder whose name contains "discography", with all its subfolders |

- `wishlist.max_downloads` and the item's Max Downloads do not apply to album and discography items; the item is
  disabled once the folder is queued.
- `wishlist.filter` and the item's filter still apply, so only the audio files of the folder come along.
- A discography picks the folder with the most matching files, then the best quality. The per-search safety limit
  of 50 files does not apply to it; it does apply to an album folder.
- The mode is derived from the search text, not stored: editing the text changes it. The API returns it per item as
  `searchMode` (`track`, `album` or `discography`) and `soulseekSearchText`; the Wishlist page shows an **Album** or
  **Discography** badge with the real search text in its tooltip.
- Discography and label-crate jobs create their wishlist items in album mode (`<artist> <title> album`); a release is
  Completed once its album folder is queued.
- A title that itself ends with "album" (`The White Album`) is read as album mode; add `album` once more to search
  for the title itself (`Beatles The White Album album`).

## Unseen Results Badge

Wishlist items show a red **"N new"** badge when there are visible hits from the most recent search that you haven't viewed yet. Locked results hidden by normal search filtering are counted separately in the hit tooltip, but they do not inflate the visible new-results badge. The badge clears when you:

- Expand the search history for that item
- Click "Mark All Viewed" in the header
- View the linked search results page

## Search History

Each wishlist item tracks its search history. Click the **angle-down** button on an item to see:

- All past searches for that item
- Source badge (wishlist / auto-replace / manual)
- Response count and file count per search
- **Inline results**: Click the angle-down on any search to see results without leaving the page

## View Modes

The Wishlist page supports two view modes:

- **Table view**: Traditional columnar layout with checkboxes for bulk selection
- **Card view**: Expandable cards showing search text, filter badge, stats, and quick actions inline

Toggle between them using the table/grid buttons in the header.

The toolbar can filter the page to matching text, new results only, enabled items, auto-download items, or items with visible hits. Sort options include newest added, alphabetical order, last searched, new results first, and most visible hits. These view choices are saved in the browser.

## Bulk Operations

Select multiple items using checkboxes, then use the action bar to:

- **Edit filters** for all selected items, including applying `mp3 minbr:320`
  or clearing filters by leaving the field blank
- **Enable** all selected items
- **Disable** all selected items
- **Delete** all selected items

The bulk filter action updates existing Wishlist rows in one atomic request; it
does not require deleting and re-adding them, and a missing ID causes the whole
operation to roll back. A later Lidarr wanted sync can refresh a Lidarr-owned
row back to the quality profile's filter.

## Filter Presets

The wishlist modal provides quick-select filter buttons:

| Preset | Filter String | Description |
|--------|--------------|-------------|
| FLAC | `flac` | FLAC only |
| MP3 | `mp3` | MP3 only |
| MP3 320+ | `mp3 minbr:320` | MP3 at 320 kbps or higher |
| FLAC + MP3 | `flac OR mp3` | Either format |
| FLAC + ALAC | `flac OR alac` | Apple Lossless or FLAC |
| Lossless | `flac OR alac OR wav OR ape` | All common lossless formats |
| Any | *(empty)* | Accept any file format |

Positive terms within one branch are filename alternatives. `OR` starts a new
branch, so each branch keeps its own metadata constraints. Prefix a word with
`-` to reject paths containing it globally, or quote a phrase to keep its words
together. For example:

```text
mp3 minbr:320 OR aac minbr:256 OR m4a minbr:256
```

accepts MP3 files at 320 kbps or higher, or AAC/M4A files at 256 kbps or
higher. It does not accept MP3 at 256 kbps, AAC at 192 kbps, or a FLAC file.
This form is different from `mp3 OR aac minbr:256`: the first branch has no
bitrate floor, while the second branch does. A global exclusion applies to
every branch, for example `flac minbr:800 OR mp3 minbr:320 -demo`.

A bare term such as `flac` matches anywhere in the path, so `cover.jpg` inside an
`Album [FLAC]` folder passes. Prefix the term with a dot to match the file
extension only: `.flac OR .wav` accepts `01.flac` and `02.wav` and rejects the
cover art.

### Instance-wide filter and download limit

Two options apply to every wishlist item on top of its own settings, whatever
created it (the UI, the API, Lidarr, a browser extension):

```yaml
wishlist:
  filter: ".flac OR .wav OR .alac OR .aiff OR .aif OR .m4a" # AND-ed with each item's own filter
  max_downloads: 1 # one file per item, never a whole folder (except album/discography mode); empty = the item decides
```

Environment variables: `WISHLIST_FILTER`, `WISHLIST_MAX_DOWNLOADS`.

### Which file a track item downloads

For a track item (neither album nor discography mode) a result is only downloaded when it is the track asked for:

- **The title is in the file name itself.** Folder names do not count, with one exception: the artist may be left
  out of the file name when a folder names exactly that artist (`Artist` or `Artist - Album`). A folder never
  supplies words of the title, so `Everybody.flac` in a folder called `Alarma` is not a match for "Space Motion
  Alarma".
- **The version is the one asked for.** A search without a version ("Artist Title", or "Artist Title Original
  Mix") accepts files without a version and files named `Original Mix`; it rejects every remix, edit, rework, dub,
  VIP, live, acoustic, instrumental, acapella, radio edit, club mix, extended mix, remaster and the like, also one
  by the artist itself. A search with a version ("Artist Title Franky Rizardo Remix", "Artist Title Extended Mix")
  accepts only files with that same version. "Original Mix" is left out of the text sent to Soulseek, because many
  originals do not spell it out.

A rejected result is never downloaded, also not when nothing else is on offer: the item stays enabled and searches
again later. The same two checks apply to replacement sources (auto-replace and auto-retry) and to the "already
owned" check.

**Original and Extended Mix.** A search without any version (and without "Original Mix" in it) takes two files from
the same results: the best original (no version, or `Original Mix`) and the best plain `Extended Mix`. A remix in its
extended version (`Somebody Remix (Extended Mix)`) is a remix and is rejected. Each of the two follows up a failed
download with the next result of the same search, as described under "Auto-Disable Behavior" above. The item is done once
the original has come in and the extended mix has come in too, has no result left to try, or was never found. The
extended mix is never searched for on its own:

- When only the extended mix was found and has come in, the item is done; it does not search for the original again.
- When every result of one of the two has failed while the original is not in, the item repeats its search once,
  for whatever is still missing. When the original is in, a failed extended mix does not bring about another search.
- An original that is already owned (shared locally or downloaded) switches the item off without searching. An
  extended mix that is shared locally does not: the item searches for the original alone, and is done when that
  search finds none.

A search with "Original Mix" takes only the original, a search with "Extended Mix" only the extended mix. Each download
keeps its own version when it is replaced.

The results that pass are ranked together, across all peers and folders:

1. A FLAC or ALAC only goes before AIFF/AIF/WAV when it is shown to be of higher quality: its bit depth and sample
   rate are both at least those of the best uncompressed result, and one of them is higher than both that result and
   16 bit / 44.1 kHz. An unknown bit depth or sample rate counts as 16 bit / 44.1 kHz.
2. AIFF/AIF/WAV before FLAC/ALAC.
3. The largest file.

So a 24-bit/96 kHz FLAC wins from a 16-bit AIFF, but a 16-bit FLAC, or one of unknown quality, does not. Lossy
results (`.mp3`, `.m4a` and the like) always come after every lossless one. Album and discography items keep their
own ranking of complete folders.

### Searching less for what is not there, and not for what you already have

```yaml
wishlist:
  empty_result_retry_hours: 24 # an item whose last search found nothing usable is searched again after this long; 0 = every cycle
  skip_owned: true # switch a track item off without searching when a lossless copy is already shared locally
```

Environment variables: `WISHLIST_EMPTY_RESULT_RETRY_HOURS`, `WISHLIST_SKIP_OWNED`.

`empty_result_retry_hours` applies to an item whose last background search ended with zero visible hits (nothing
found, or everything filtered out). It is then left alone for that long instead of being searched every cycle.
"Search now" is never delayed, an edited search text or filter is searched at the next cycle, a search that ended
in an error does not start the wait, and items owned by a discography or label-crate job keep the job's own
schedule.

`skip_owned` looks in the local share index before a track item is searched. The item is switched off, and nothing
is searched or downloaded, when a shared file meets all of these:

- it is lossless: `.flac`, `.wav`, `.aiff`, `.aif`, `.alac`, `.ape` or `.wv` (an `.mp3` never counts, and neither
  does `.m4a`, which may be lossy);
- no folder on its path has "incomplete" or "downloading" in its name, and it is not inside the configured
  incomplete directory;
- its own file name, not a folder name, contains every word of the search text as a whole word;
- its file name names the same version as the search text (see "Which file a track item downloads"): a remix,
  edit, extended mix, remaster and the like only counts when the search text asks for that version. The rule on
  folders for unfinished downloads applies to the real path on disk, not only to the shared name.

Every doubt counts as "not owned", because a wrong match would keep the track from ever being downloaded: a search
text of one word, or one with an exclusion (`-live`), `OR` or a quoted phrase, is never matched this way. The share
index is as fresh as the last share scan. Album and discography items are not checked.

Because the share index lags behind, `skip_owned` also looks at the downloads that have already succeeded for
another request: another wishlist item or a manual download. The same rules apply to the downloaded file's name and
folder, and the file must still be on disk where it was saved. This is what stops the second of two items with
nearly the same search text ("David Guetta Chris Willis Love Is Gone" and "David Guetta Love Is Gone") from
fetching the same track again. An item's own earlier downloads are left to its download limit.

`minbr:<kbps>` (also accepted as `minbitrate:<kbps>`) checks the bitrate
reported in search-result metadata. A value of `minbr:320` rejects a 128-kbps
MP3 even when its filename has the right extension. A missing bitrate never
satisfies a bitrate floor, including for mesh-derived results. Mesh discovery
does not apply Soulseek operator/server term suppression; the user's local
format, bitrate, path, and peer-ignore filters still apply.

### Smart Low-Result Retry

Wishlist/Lidarr searches keep the exact query as the first attempt. If that
attempt returns fewer than 10 Soulseek peer responses **and** fewer than 10
files, slskdN may make up to two additional, sequential Soulseek searches that
remove suppressed or leading terms. This handles operator-suppressed artist
terms such as:

~~~text
Linkin Park Meteora
  -> Park Meteora          (removes known suppressed "Linkin")
  -> Linkin Meteora        (generic fallback: removes leading "Park")

Tate McRae greedy
  -> McRae greedy          (generic fallback: removes leading "Tate")
  -> Tate greedy           (generic fallback: removes second-leading "McRae")
~~~

The fallback uses a two-tier strategy:

1. **Known suppressed terms** — slskdN maintains a registry of terms confirmed
   to be blocked by the Soulseek network operator (e.g., `Linkin`, `Metallica`).
   When a query contains a known suppressed term, that term is removed first
   regardless of its position in the query.
2. **Generic leading-term removal** — for queries without known suppressed terms,
   or as a secondary fallback, the first and second leading terms are removed
   sequentially. This catches newly-suppressed terms before they are added to
   the registry.

The registry lives in `src/slskd/Search/SuppressedTermRegistry.cs` and is
updated as new blocked terms are discovered through user reports or network
testing. To add a newly-discovered blocked term, add an entry to the
`KnownSuppressedTerms` dictionary with `null` as the value (removal is the
workaround; alternate substitutions can be added later if a suitable one is
found).

The fallback is restricted to Wishlist-originated searches, charges every
additional search to the existing Soulseek safety limiter, uses a short
per-query timeout, and stops as soon as a fallback produces enough results.
Manual, auto-replace, and other search sources are never broadened
automatically. Queries containing quotes, OR, exclusions, or other explicit
syntax are also left unchanged. Mesh searches continue to receive the raw
original query and do not inherit this Soulseek fallback or any Soulseek
operator term suppression.

For automatic downloads, slskdN first keeps only files that satisfy one
complete branch, groups them by peer and directory, and chooses the best copy
of each track name so an album does not enqueue duplicate MP3/FLAC copies. It
prefers coverage up to the item's remaining download limit, then compares
quality: lossless formats rank above lossy formats, and lossy codecs use a
codec-aware effective bitrate rather than comparing AAC/Opus/MP3 numbers as if
they were identical. Known metadata beats unknown metadata; source availability
and ranking break quality ties.

## Ignoring One Persistent False Positive

Wishlist search results provide **Ignore for Wishlist** beside each peer folder. It permanently hides only that peer's copy of that folder from the current wishlist item. The peer's other folders and results remain visible, and the same folder can still appear in unrelated searches.

Ignored folders are excluded from visible-hit counts, album candidates, and automatic-download selection. Edit the wishlist item to review its ignored folders and restore any folder. The ordinary red close action remains temporary and only hides the peer response until the current search view resets.

## Search Retention

Searches accumulate over time. To prevent the database from growing indefinitely:

- **Max Age (days)**: Searches older than this are automatically deleted
- **Max Count**: Only the N most recent searches are kept; oldest are deleted first
- **Cleanup Interval**: How often the automatic cleanup runs (default: 86400 seconds = daily)

You can also trigger manual cleanup from the Searches page or via API:

```
POST /api/v0/searches/cleanup?maxAgeDays=30&maxCount=1000
```

## Search Sources

Each search is tagged with its source:

| Source | Color | Description |
|--------|-------|-------------|
| Manual | Grey | Started from the Search page by the user |
| Wishlist | Blue | Triggered by a wishlist item's scheduler |
| Auto-Replace | Orange | Triggered by the auto-replace feature for file replacements |

Use the source filter on the Searches page to view only searches from a specific source.

## API Endpoints

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/v0/wishlist` | List all wishlist items |
| POST | `/api/v0/wishlist` | Create a new wishlist item |
| PUT | `/api/v0/wishlist/{id}` | Update a wishlist item |
| PUT | `/api/v0/wishlist/bulk-filter` | Atomically apply one filter to selected wishlist item IDs |
| DELETE | `/api/v0/wishlist/{id}` | Delete a wishlist item |
| POST | `/api/v0/wishlist/{id}/run` | Run a wishlist search now |
| GET | `/api/v0/wishlist/{id}/searches` | Get search history for an item |
| GET | `/api/v0/wishlist/{id}/ignored-results` | List persistently ignored peer folders |
| POST | `/api/v0/wishlist/{id}/ignored-results` | Ignore one peer folder for this item |
| DELETE | `/api/v0/wishlist/{id}/ignored-results/{ignoredResultId}` | Restore an ignored peer folder |
| POST | `/api/v0/wishlist/{id}/mark-viewed` | Mark one item as viewed |
| POST | `/api/v0/wishlist/mark-all-viewed` | Mark all items as viewed |
| POST | `/api/v0/wishlist/import/csv` | Import wishlist items from CSV |
| POST | `/api/v0/searches/cleanup` | Run search retention cleanup |
| DELETE | `/api/v0/searches` | Delete all completed searches |

Bulk filter updates send the selected IDs and one filter expression together:

```json
{
  "ids": ["<wishlist-id-1>", "<wishlist-id-2>"],
  "filter": "mp3 minbr:320 OR aac minbr:256 OR m4a minbr:256"
}
```
