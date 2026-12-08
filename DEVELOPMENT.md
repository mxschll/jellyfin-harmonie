# Development

## Local install on macOS

```bash
./scripts/install-local.sh
```

Builds the target matching the DMG-installed Jellyfin Server, replaces the local plugin, and restarts the server if it was running. Plugin configuration is preserved. Logs are in `~/Library/Application Support/jellyfin/log/`.

The defaults match a normal macOS DMG installation. Override them when needed:

```bash
JELLYFIN_APP=/path/to/Jellyfin.app \
JELLYFIN_DATA_DIR=/path/to/jellyfin-data \
./scripts/install-local.sh
```

The script finds `dotnet` on `PATH` or a Homebrew `dotnet` / `dotnet@9` installation. Set `DOTNET` to override it. The SDK must be at least as new as the target framework for the installed server (.NET 10 for Jellyfin 12).

## Multi-targeting

The plugin targets `net8.0` (Jellyfin 10.10.x), `net9.0` (Jellyfin 10.11.x) and `net10.0` (Jellyfin 12.x) from a single source tree. Each release publishes one ZIP per ABI; `manifest.json` carries one version entry per ABI, and Jellyfin installs the highest version whose `targetAbi` it satisfies. The version string encodes the target ABI in its fourth component: `X.Y.Z.0` is 10.10, `X.Y.Z.1` is 10.11, `X.Y.Z.2` is 12.

Namespace moves between Jellyfin's data and database packages are handled by per-target `Using` aliases in `Directory.Build.props`; the few remaining API differences live in `#if` blocks and in `JellyfinCompat`, which probes the host at runtime for changes within the 10.11 line.

## Pre-releases

The Pre-release workflow publishes a test build of any branch without touching the stable catalog. Start it under Actions > Pre-release > Run workflow and pick the branch; only the repository owner can run it. It builds and tests the branch's latest commit, then replaces the GitHub release tagged `prerelease` with one ZIP per ABI and a `manifest.json`. There is one pre-release at a time, so a run on another branch replaces the previous build.

A server gets test builds once this URL is added under Dashboard > Catalog > Repositories:

```
https://github.com/mxschll/jellyfin-harmonie/releases/download/prerelease/manifest.json
```

Test builds are versioned `X.Y.9nn`, with `X.Y` taken from the latest release. Jellyfin installs the highest version it finds, so a test build wins over every release of that line, and the next minor or major release replaces it. To go back to a stable release before that, uninstall the plugin and install it again.

## REST endpoints

All under `/Plugins/Harmonie`. All require an authenticated Jellyfin user except the Rewind video download, which accepts anyone who holds its link.

| Method | Path | Purpose |
| --- | --- | --- |
| `GET` | `/Status` | Live view of harmonie's `/api/v1/status`. |
| `POST` | `/Status/Test` | Test connectivity against unsaved form values. |
| `GET` | `/Scan` | Current scan state. |
| `POST` | `/Scan?force=true\|false` | Trigger a scan. |
| `POST` | `/Playlists/{playlistId}/Refresh` | Refresh a single smart playlist. |
| `GET` | `/PathSuggestions` | Library paths from harmonie and Jellyfin, for the path-mappings UI. |
| `GET` | `/Rewind/{token}/{fileName}` | Download a Rewind video. No sign-in; the token is the credential. |
| `POST` | `/Rewind/Rebuild` | Queue a run of the Rewind task that rebuilds every user's current Rewind. Administrators only. |

## Rewind

`tools/RewindPreview` renders the Rewind video from a music folder with made-up listening numbers, so the design can be checked without a server:

```bash
dotnet run --project tools/RewindPreview -- /path/to/music rewind.mp4 frames
```

`scripts/seed-rewind.py` creates a demo user on a local server and writes a year of made-up listens for it into the listening database. Run the Rewind task or call `/Rewind/Rebuild` afterwards.

## Track matching

Harmonie identifies tracks by absolute filesystem path; Jellyfin identifies them by GUID. The plugin bridges them by:

1. Resolving each seed in harmonie via `GET /api/v1/tracks/resolve`. Tags first (`artist`, `album`, `title`, `track#`), path fallback.
2. Building an in-memory index of the Jellyfin audio library on every refresh: `(artist, album, title, track#)` to `BaseItem.Id`, plus path to `BaseItem.Id`.
3. Resolving each harmonie match against that index.

If tags are clean this works without any path config. If tags don't match, the plugin falls back to absolute path comparison, with optional user-configured prefix substitutions for cases where harmonie and Jellyfin see the library at different mount points.

## Releasing

Versioning is tag-driven. A push to `main` that touches plugin code computes the next version, runs the build and tests, packages both ABIs, creates the tag and GitHub Release, then updates `manifest.json`.

Bump level is derived from the **Conventional Commits prefix** on the subject line of the HEAD commit:

| Subject prefix | Effect |
| --- | --- |
| `feat!:` (or `feat(scope)!:`) | Major bump (`1.2.3` → `2.0.0`) |
| `feat:` (or `feat(scope):`) | Minor bump (`1.2.3` → `1.3.0`) |
| `docs:`, `chore:`, `ci:` | Skipped (no tag, no release) |
| `fix:`, `refactor:`, `perf:`, `test:`, `style:`, `build:`, anything else | Patch bump |

Subject-only matching is deliberate: prefixes inside the body, code blocks, or a quoted PR description don't fire. For PR merges, set the squash commit's subject (the easiest is to use the PR title).

To ship a release manually without changing the convention (e.g. an out-of-band major), push a tag directly:

```
git tag v2.0.0
git push origin v2.0.0
```

The Actions UI's **Run workflow** button takes a `level` input (`patch` / `minor` / `major`) for ad-hoc bumps without a code change.

The git tag is three-octet semver (`v1.0.0`); the per-ABI build appends a fourth octet for the Jellyfin manifest convention: `X.Y.Z.0` for net8.0/10.10, `X.Y.Z.1` for net9.0/10.11, `X.Y.Z.2` for net10.0/12.
