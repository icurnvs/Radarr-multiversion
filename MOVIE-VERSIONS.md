# Testing movie versions

This branch adds independent searches, upgrades and file management for movie versions to [Radarr develop at 517efb811](https://github.com/Radarr/Radarr/tree/517efb811a5e7be33f85ada12164ffcd8895f354). It adapts [Zeus’s parent-movie cleanup, multiple-file import and profile selection](https://github.com/Radarr/Radarr/commit/5ad3f96e0f7779353a9aa28eb6653d130c3441c1). An independent version ID lets several copies share a quality profile.

**Use a separate app-data directory, database and test media folder.** Never run upstream Radarr on a migrated database or share a writable library with another instance. A backup of the database alone cannot undo file moves. Keep a matching copy of your media. Source builds disable the built-in upstream binary updater.

## Try the workflow

1. Open a movie and find **Versions**. The initial default holds the existing profile and any valid file assignment. Edit that row to describe your existing copy. If its criteria change, check the file and confirm the assignment.
2. Choose **Add version**. Pick a distinct label, optional cut, presentation, master, resolution and quality profile. Use **Add another combination** for additional rows. Review the preview and overlap warnings before saving.
3. Choose **Interactive Search** on a version to preview the match evidence and rejection reasons. **Automatic Search** on the same row looks for a qualifying release for that version. The toolbar searches the entire movie. A search can grab more than one release.
4. For a file that needs review, open **Manual Import** and choose one target per source. The picker identifies the existing file a replacement would affect. Review the quality, resolution and replacement prompt. Use **Copy** to leave test sources available.
5. To organize a file already registered in the library, use the Versions controls. Unassigning a file or removing a version leaves the media on disk. Select another default before removing the current default. Deleting a file leaves the requested version in place. Whole-movie deletion can remove the entire folder.

| Example label | Cut | Resolution | Profile |
| --- | --- | --- | --- |
| Theatrical HD | Theatrical | 1080p | HD-1080p |
| Theatrical UHD | Theatrical | 2160p | Ultra-HD |
| Director HD | Director's Cut | 1080p | HD-1080p |
| Director UHD | Director's Cut | 2160p | Ultra-HD |

IMAX can be a presentation and Remastered can be a master requirement alongside any cut. You can leave the cut open and keep just two resolutions. Choose a profile that allows the resolution and can reach its cutoff. Two versions may use the same profile.

## Wanted and library progress

Open **Wanted → Missing** to see monitored versions without a file. **Wanted → Cutoff Unmet** shows the assigned versions that can still improve under their quality profile, with the quality or custom format score that falls short. A movie can appear on both pages. With the four versions above, a missing Theatrical UHD and a Director UHD WEB-DL below a Blu-ray cutoff appear separately. The library shows three of four available.

Use the search buttons on one version to target it. Selecting a movie in Wanted includes just the versions listed for that movie in the current view. **Search All** uses the same eligibility rules across the monitored library. Queue and history entries show the version label when Radarr knows the target.

Pausing a version removes it from progress and automatic searches while keeping its files. Pausing a movie suspends all its automatic searches and preserves each version’s switch. The unmonitored Wanted filter lets you inspect paused movies. Files awaiting review need a manual decision. Unassigned files still count toward the file total and disk usage.

## Reuse a version set

1. Go to **Settings → Profiles → Movie version sets → Add version set**. Name the set, add the combinations you want, choose one default and save. A profile referenced by a set must stay available until you change or delete the set.
2. Choose the set when adding a movie, importing a library, adding from Discover, or configuring an import list or collection. Review the criteria and profiles. Leaving the selection empty creates one default version with the selected quality profile.
3. To add versions to existing movies, select them in the library and choose **Apply version set**. Preview the proposed additions and skips before applying. An existing label or matching criteria causes a skip. Existing defaults, profiles, paused settings and file assignments stay in place. Each movie is updated separately. After an interruption, preview again to see what remains.

Lists and collections use the latest saved set when adding new movies. Editing a set or syncing the same list again leaves already added movies alone. Clear the set on any lists and collections that reference it before deleting it.

## How Radarr chooses a version

- Radarr reads labels from the release, indexer, folder and filenames, then checks available media information. It recognizes forms such as `Director’s Cut`, `Directors.Cut` and `4K`. No cut label means unknown. To accept unlabelled copies, leave **Cut** blank. An explicitly theatrical target requires a theatrical label. An original master also needs positive evidence.
- A rule that adds constraints to another matching rule wins. For example, IMAX + Remastered + 2160p wins over IMAX alone. IMAX and Remastered alone both match the same release without either taking priority, so Radarr leaves it for review. Ownership is decided before monitoring, queue and cutoff checks. A paused or satisfied target cannot fall through to a less specific rule.
- RSS, pushed releases and searches compare each candidate with its target’s file, profile, quality cutoff and custom formats.
- A delayed release or failed-download retry keeps its original target and revision. When the client reports a stable download ID, Radarr can recover the assignment after a restart. A client without a stable ID may need Manual Import. A changed target, a contradictory resolution, or several possible movie files will also require review. Replaying a completed download does not replace another copy.
- Review results on a test library first. Labels can be wrong. This is metadata matching and does not identify cuts by comparing the video itself.

## What is protected

- The first start applies a fork-specific migration after the normal migrations on SQLite or PostgreSQL. It leaves filenames and file IDs alone. Stale or inconsistent links are logged and unmatched files remain available for review.
- New versioned imports use the label and quality. The naming token is `{Movie Version}`. Use distinct sanitized names. A conflicting batch is rejected before transferring its first file. Each successful file has its own transaction, so a later I/O failure does not roll back earlier imports.
- For an explicit replacement the server checks the version revision and current file ID, stages and verifies the transfer, saves the prior file under a temporary name, then commits ownership, sidecar links and import history together. It verifies the installed video before recycling the old one. SHA-256 verification reads full files and can be slow on network storage.
- Recovery uses `version-imports/<movieId>.json` under app data and hidden stage and backup files in the destination folder. Startup and subsequent file operations reconcile them against the committed assignment. If the folder is offline or a hash or owner differs, restore access and inspect the logs, files and journal before retrying. Preserve all copies while investigating. Recovery may intentionally leave the download source behind.
- A uniquely matching filename stem links subtitles and file-specific extras. Shared artwork stays at movie scope. Keep existing sidecars when replacing video and review any conflicting new subtitle separately.
- A single unrestricted default continues through the standard workflow. A version marked for review keeps its assignment until you confirm or correct it. Custom import scripts are refused for staged transfers. Adding multiple versions saves rows in order. If one fails, review the saved rows before retrying.

## API notes

The [v3 schema](src/Radarr.Api.V3/openapi.json) includes the version resources. List with `GET /api/v3/movieversion?movieId=1`, create with `POST /api/v3/movieversion`, and edit with `PUT /api/v3/movieversion/{id}` using the current revision. Include `?revision=…` for deletion. Assign with `PUT /api/v3/movieversion/{id}/file` and the file ID, target revision and source version ID if already assigned. Unassign with `DELETE /api/v3/movieversion/{id}/file?movieFileId=…&revision=…`.

To search one version, call `GET /api/v3/release?movieId=1&movieVersionId=2&movieVersionRevision=3` with the current IDs. Use the returned `indexerId`, `guid`, `movieVersionId` and `movieVersionRevision` together when posting a grab to `/api/v3/release`. The server rechecks the current assignment and eligibility. For a targeted automatic search, submit `{"name":"MoviesSearch","movieIds":[1],"movieVersionId":2,"movieVersionRevision":3}` to `/api/v3/command`. Omit both version fields for a movie-wide search.

Each manual command file carries `movieVersionId`, `movieVersionRevision` and `expectedMovieFileId`. Use zero for an empty target. On a stale edit or import, reload the assignments and review the new target. The legacy movie file pointer is a display fallback and does not authorize a replacement.

### Wanted and version sets

`GET /api/v3/wanted/missing` and `GET /api/v3/wanted/cutoff` still paginate and count movies. Each record includes `wantedVersionIds`. The `versions` entries expose `wantedMissing`, `wantedCutoff` and an optional `upgradeReason`. To search only the matching versions on selected rows, send `{"name":"MoviesSearch","movieIds":[1],"movieVersionIds":[2,3]}` to `/api/v3/command`. Use the singular ID and revision for a single revision-checked search.

Use `/api/v3/movieversionset` to list and create sets. Send `{"revision":1,"movieIds":[1,2]}` to `POST /api/v3/movieversionset/{id}/preview` and then to `/apply` on the same set. Each movie returns `added` and `skipped` lists. To opt in on creation, include `movieVersionSetId` and `movieVersionSetRevision` in `addOptions`. Import lists and collections store the nullable `movieVersionSetId` directly.

### Notifications

Webhooks retain the existing movie and file fields. Movie payloads include `versions`, and file payloads include `movieVersionId` when assigned. Grab, import, manual interaction and file deletion events can also carry a top-level `movieVersion` with the target ID, revision, label, cut, presentation, remaster flag, resolution and profile ID. An older download may have only the original identity and label.

Custom script notifications expose the same fields with the prefix `Radarr_MovieVersion_` and suffixes `Id`, `Revision`, `Label`, `Cut`, `Presentation`, `Remastered`, `Resolution` and `QualityProfileId`. Movie add, delete and rename events include comma-separated `Radarr_MovieVersion_Ids`. Rename also includes pipe-separated `Radarr_MovieVersion_Labels` in file order.

## Test automatic search and upgrades

With the dependencies below installed, run the following from the fork checkout.

```sh
python3 tests/movie_versions_search_smoke.py _output/net10.0/Radarr
python3 tests/movie_versions_wanted_smoke.py _output/net10.0/Radarr
```

The Wanted test compares the movie list and detail responses with both Wanted pages. It checks pausing, resuming, a targeted search, the resulting local webhook, unassigned files and movie-level pagination using generated test media.

The test uses a temporary SQLite library, generated clips and local mock Newznab and SABnzbd endpoints. It checks scoped and movie-wide searches, stable version assignments after restart, a contradictory file held for review, replay protection and a WEB-DL to Blu-ray upgrade with a sibling cut on disk. The RSS scenario keeps an HD job active while one UHD job waits and the other fails and retries. It completes the three jobs in reverse order and checks the contents of every file after each import. Use `--completion-only` or `--rss-only` to run those scenarios separately.

## Reproduce the preservation test

Build the pinned upstream revision and this branch in separate checkouts. Use the SDK from [global.json](global.json) and the frozen Yarn lockfile. Follow [the repository build instructions](CONTRIBUTING.md) for your operating system. On macOS and Linux ensure each output contains the console app, Radarr.Mono, FFprobe and the native runtime dependencies.

With Python 3 and FFmpeg with libx264 available, run both commands from the fork checkout. The paths below assume the upstream checkout is in the adjacent `Radarr-upstream` directory.

```sh
python3 tests/movie_versions_smoke.py ../Radarr-upstream/_output/net10.0/Radarr _output/net10.0/Radarr
python3 tests/movie_versions_smoke.py ../Radarr-upstream/_output/net10.0/Radarr _output/net10.0/Radarr --separate
```

The script starts temporary loopback instances, seeds only the disposable SQLite database, imports a legacy sample through upstream and then upgrades it. It generates distinguishable 1080p and 2160p clips and subtitles, checks conflicting and stale batches, runs scans and housekeeping twice, renames and moves the movie, restarts, replaces one copy and compares IDs, hashes, subtitle links and history. Temporary data is removed at exit. No indexer or download client is required.

Additional coverage lives in `MovieVersionMigrationFixture`, `MovieVersionServiceFixture`, `MovieFileFixture`, `VersionSidecarFixture` and `VersionImportServiceFixture`. The database fixtures use SQLite by default. For PostgreSQL set `Radarr__Postgres__Host`, `Radarr__Postgres__Port`, `Radarr__Postgres__User` and the password if required on a disposable test server. Tests create and drop their own databases.

To return to upstream, stop the fork and restore the matching pre-migration database, configuration and media snapshot. There is no in-place downgrade.
