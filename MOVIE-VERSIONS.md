# Testing movie versions

This branch adds manual version management to [Radarr develop at 517efb811](https://github.com/Radarr/Radarr/tree/517efb811a5e7be33f85ada12164ffcd8895f354). It adapts [Zeus’s parent-movie cleanup, multiple-file import and profile selection](https://github.com/Radarr/Radarr/commit/5ad3f96e0f7779353a9aa28eb6653d130c3441c1). An independent version ID lets several copies share a quality profile.

**Use a separate app-data directory, database and test media folder.** Never run upstream Radarr on a migrated database or share a writable library with another instance. A backup of the database alone cannot undo file moves. Keep a matching copy of your media. Source builds disable the built-in upstream binary updater.

## Try the workflow

1. Open a movie and find **Versions**. The initial default holds the existing profile and any valid file assignment. Edit that row to describe your existing copy. If its criteria change, check the file and confirm the assignment.
2. Choose **Add version**. Pick a distinct label, optional cut, presentation, master, resolution and quality profile. Use **Add another combination** for additional rows. Review the preview and overlap warnings before saving.
3. Open **Manual Import** and choose one target per source. The picker identifies the existing file a replacement would affect. Review the quality, resolution and replacement prompt. Use **Copy** to leave test sources available.
4. To organize a file already registered in the library, use the Versions controls. Unassigning a file or removing a version leaves the media on disk. Select another default before removing the current default. Deleting a file leaves the requested version in place. Whole-movie deletion can remove the entire folder.

| Example label | Cut | Resolution | Profile |
| --- | --- | --- | --- |
| Theatrical HD | Theatrical | 1080p | HD-1080p |
| Theatrical UHD | Theatrical | 2160p | Ultra-HD |
| Director HD | Director's Cut | 1080p | HD-1080p |
| Director UHD | Director's Cut | 2160p | Ultra-HD |

IMAX can be a presentation and Remastered can be a master requirement alongside any cut. You can leave the cut open and keep just two resolutions. Resolution checks use the file quality and any available media evidence. The user identifies the cut, presentation and master. Matching these automatically is future work.

## What is protected

- The first start applies a fork-specific migration after the normal migrations on SQLite or PostgreSQL. It leaves filenames and file IDs alone. Stale or inconsistent links are logged and unmatched files remain available for review.
- New versioned imports use the label and quality. The naming token is `{Movie Version}`. Use distinct sanitized names. A conflicting batch is rejected before transferring its first file. Each successful file has its own transaction, so a later I/O failure does not roll back earlier imports.
- For an explicit replacement the server checks the version revision and current file ID, stages and verifies the transfer, saves the prior file under a temporary name, then commits ownership, sidecar links and import history together. It verifies the installed video before recycling the old one. SHA-256 verification reads full files and can be slow on network storage.
- Recovery uses `version-imports/<movieId>.json` under app data and hidden stage and backup files in the destination folder. Startup and subsequent file operations reconcile them against the committed assignment. If the folder is offline or a hash or owner differs, restore access and inspect the logs, files and journal before retrying. Preserve all copies while investigating. Recovery may intentionally leave the download source behind.
- A uniquely matching filename stem links subtitles and file-specific extras. Shared artwork stays at movie scope. Keep existing sidecars when replacing video and review any conflicting new subtitle separately.
- A single unrestricted default continues through the standard workflow. Additional versions, unresolved files, constraints or a paused child version require manual selection. Per-version release matching, automatic grabs, retries and Wanted views are outside this milestone. Custom import scripts are refused for staged transfers. Adding multiple versions saves rows in order. If one fails, review the saved rows before retrying.

## API notes

The [v3 schema](src/Radarr.Api.V3/openapi.json) includes the version resources. List with `GET /api/v3/movieversion?movieId=1`, create with `POST /api/v3/movieversion`, and edit with `PUT /api/v3/movieversion/{id}` using the current revision. Include `?revision=…` for deletion. Assign with `PUT /api/v3/movieversion/{id}/file` and the file ID, target revision and source version ID if already assigned. Unassign with `DELETE /api/v3/movieversion/{id}/file?movieFileId=…&revision=…`.

Each manual command file carries `movieVersionId`, `movieVersionRevision` and `expectedMovieFileId`. Use zero for an empty target. On a stale edit or import, reload the assignments and review the new target. The legacy movie file pointer is a display fallback and does not authorize a replacement.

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
