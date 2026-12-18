"""Offline acceptance test. Requires two locally built Radarrs, Python 3 and ffmpeg."""
import argparse
import hashlib
import json
import os
import secrets
import socket
import sqlite3
import subprocess
import tempfile
import time
from contextlib import contextmanager
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen


@contextmanager
def instance(binary, base):
    data = base / "data"
    data.mkdir(exist_ok=True)
    key = secrets.token_hex(16)
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    (data / "config.xml").write_text(
        f"<Config><Port>{port}</Port><BindAddress>127.0.0.1</BindAddress><ApiKey>{key}</ApiKey>"
        "<AnalyticsEnabled>False</AnalyticsEnabled><UpdateAutomatically>False</UpdateAutomatically>"
        "<AuthenticationMethod>None</AuthenticationMethod><AuthenticationRequired>DisabledForLocalAddresses"
        "</AuthenticationRequired><LogLevel>debug</LogLevel></Config>"
    )
    # A local Radarr environment must never select a real PostgreSQL database for this test.
    env = {k: v for k, v in os.environ.items() if not k.lower().startswith("radarr__")}
    with (base / "server.log").open("a") as log:
        process = subprocess.Popen([str(binary.resolve()), "-nobrowser", "-nosingleinstancecheck",
                                    f"-data={data}"], cwd=base, env=env,
                                   stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT)

        def api(path, body=None, method=None):
            request = Request(f"http://127.0.0.1:{port}/api/v3/{path}",
                              data=json.dumps(body).encode() if body is not None else None,
                              headers={"X-Api-Key": key, "Content-Type": "application/json"}, method=method)
            try:
                with urlopen(request, timeout=10) as response:
                    return json.loads(response.read() or b"null")
            except HTTPError as error:
                raise RuntimeError(f"{path}: {error.code} {error.read()[:600]}") from error

        try:
            for _ in range(150):
                if process.poll() is not None:
                    raise RuntimeError("Radarr exited during startup")
                try:
                    api("system/status")
                    break
                except URLError:
                    time.sleep(0.2)
            else:
                raise TimeoutError("Radarr failed to start")
            yield api
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=15)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def command(api, name, fail=False, **fields):
    job = api("command", {"name": name, **fields})
    for _ in range(300):
        state = api(f"command/{job['id']}")
        if state["status"] in ("completed", "failed", "aborted"):
            if state["status"] != ("failed" if fail else "completed"):
                raise AssertionError((name, state["status"], state.get("message"), state.get("exception")))
            return
        time.sleep(0.1)
    raise TimeoutError(name)


def sample(folder, name, height, color, subtitle=True):
    path = folder / f"{name}.{height}p.Bluray.mkv"
    width = height * 16 // 9
    subprocess.run(["ffmpeg", "-loglevel", "error", "-f", "lavfi", "-i",
                    f"color=c={color}:s={width}x{height}:r=1:d=2",
                    "-c:v", "libx264", "-preset", "ultrafast", "-threads", "2", str(path)], check=True)
    if subtitle:
        path.with_suffix(".en.srt").write_text(f"1\n00:00:00,000 --> 00:00:01,000\n{color}\n")
    return path


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def snapshot(api, db):
    movie = api("movie/1")
    folder = Path(movie["path"])
    files = api("moviefile?movieId=1")
    assert len(files) == 4, [(f["id"], f.get("movieVersionId"), f["relativePath"]) for f in files]
    assert movie["hasFile"] and len(movie["versions"]) == 4
    assert movie["statistics"]["versionCount"] == movie["statistics"]["fulfilledVersionCount"] == 4
    assert movie["statistics"]["movieFileCount"] == 4
    assert {v["movieFileId"] for v in movie["versions"]} == {f["id"] for f in files}
    assert len(list(folder.glob("*.mkv"))) == 4
    with sqlite3.connect(db) as con:
        rows = con.execute("SELECT MovieFileId, RelativePath FROM SubtitleFiles WHERE MovieId=1").fetchall()
    assert len(rows) == 4, (rows, list(folder.iterdir()))
    result = {}
    for f in files:
        path = folder / f["relativePath"]
        sidecar = folder / dict(rows)[f["id"]]
        assert sidecar.name.startswith(path.stem + "."), (path, sidecar)
        result[f["movieVersionId"]] = (f["id"], digest(path), digest(sidecar))
    assert len(result) == 4
    return result


def main(base, upstream, fork, separate):
    print("Isolated test directory", base, flush=True)
    library = base / "library"
    library.mkdir()
    sources = base / "sources"
    sources.mkdir()
    with instance(upstream, base) as api:
        assert not api("movie")
        profiles = {p["name"]: p["id"] for p in api("qualityprofile")}
        api("rootfolder", {"path": str(library)})
        naming = api("config/naming")
        naming.update(renameMovies=True, standardMovieFormat="{Movie Title} ({Release Year})")
        api("config/naming", naming, "PUT")
        media = api("config/mediamanagement")
        media.update(importExtraFiles=True, extraFileExtensions="srt")
        api("config/mediamanagement", media, "PUT")
        qualities = {q["quality"]["name"]: q["quality"] for q in api("qualitydefinition")}

    # Only seed metadata in the stopped, temporary upstream instance. Use its API to import the file.
    db = base / "data" / "radarr.db"
    with sqlite3.connect(db) as con:
        for i, title in enumerate(["Example", "Existing", "Unmonitored"], 1):
            con.execute("""INSERT INTO MovieMetadata
                (Id, TmdbId, Title, SortTitle, CleanTitle, OriginalTitle, CleanOriginalTitle, OriginalLanguage,
                 Status, Images, Genres, Recommendations, Runtime, Year, Ratings, Keywords, LastInfoSync)
                VALUES (?, ?, ?, ?, ?, ?, ?, 1, 3, '[]', '[]', '[]', 90, 2020, '{}', '[]', CURRENT_TIMESTAMP)""",
                        (i, 10000000 + i, title, title.lower(), title.lower(), title, title.lower()))
            con.execute("""INSERT INTO Movies
                (Id, Path, MovieMetadataId, Monitored, QualityProfileId, Added, Tags, MovieFileId, MinimumAvailability)
                VALUES (?, ?, ?, ?, ?, CURRENT_TIMESTAMP, '[]', 0, 0)""",
                        (i, str(library / title), i, int(i != 3), profiles["HD-1080p"]))

    def item(movie_id, path, height, version=None):
        result = dict(movieId=movie_id, path=str(path), languages=[{"id": 1, "name": "English"}],
                      quality={"quality": qualities[f"Bluray-{height}p"], "revision": {"version": 1}})
        if version:
            result.update(movieVersionId=version["id"], movieVersionRevision=version["revision"],
                          expectedMovieFileId=version.get("movieFileId") or 0)
        return result

    with instance(upstream, base) as api:
        old_file = sample(sources, "Existing.2020", 1080, "black")
        command(api, "ManualImport", importMode="copy", files=[item(2, old_file, 1080)])
        legacy = api("movie/2")
        assert legacy["movieFileId"] > 0, legacy
        assert digest(Path(legacy["movieFile"]["path"])) == digest(old_file)
        print("Upstream single-copy import passed", flush=True)

    with instance(fork, base) as api:
        migrated = api("movie/2")
        for key in ("movieFileId", "path", "qualityProfileId", "monitored", "hasFile"):
            assert migrated[key] == legacy[key], key
        assert migrated["versions"][0]["movieFileId"] == legacy["movieFileId"]
        assert digest(Path(migrated["movieFile"]["path"])) == digest(old_file)
        assert not api("movie/3")["monitored"]
        default = api("movieversion?movieId=1")[0]
        batch = []
        expected = {}
        for i, (cut, height, color) in enumerate([("Theatrical", 1080, "red"), ("Theatrical", 2160, "blue"),
                                                   ("Director", 1080, "green"), ("Director", 2160, "yellow")]):
            label = f"{cut} {height}p"
            data = dict(movieId=1, label=label, cut=cut, resolution=height, monitored=True,
                        qualityProfileId=profiles["HD-1080p" if height == 1080 else "Ultra-HD"])
            if i == 0:
                version = api(f"movieversion/{default['id']}", {**default, **data}, "PUT")
            else:
                version = api("movieversion", data)
            source = sample(sources, f"Example.2020.{cut}", height, color)
            batch.append(item(1, source, height, version))
            expected[version["id"]] = (digest(source), digest(source.with_suffix(".en.srt")))
        # A conflicting batch must not even install its first (valid) entry.
        command(api, "ManualImport", fail=True, importMode="copy", files=batch + batch[:1])
        assert not api("moviefile?movieId=1")
        if separate:
            for entry in batch:
                command(api, "ManualImport", importMode="copy", files=[entry])
        else:
            command(api, "ManualImport", importMode="copy", files=batch)
        original = snapshot(api, db)
        assert {k: v[1:] for k, v in original.items()} == expected
        print("Four distinct files and subtitle pairs imported", flush=True)
        command(api, "ManualImport", fail=True, importMode="copy", files=batch)
        assert snapshot(api, db) == original
        for _ in range(2):
            command(api, "RescanMovie", movieId=1)
            command(api, "Housekeeping")
        assert snapshot(api, db) == original
        naming = api("config/naming")
        naming["standardMovieFormat"] = "{Movie Title} ({Release Year}) - [{Quality Title}] - {Movie Version}"
        api("config/naming", naming, "PUT")
        command(api, "RenameFiles", movieId=1, files=[v[0] for v in original.values()])
        assert snapshot(api, db) == original
        assert all(Path(f["relativePath"]).stem.endswith("p") for f in api("moviefile?movieId=1"))
        destination = library / "Moved Example"
        movie = api("movie/1")
        old_path = Path(movie["path"])
        movie["path"] = str(destination)
        # A legacy client does not know about versions.
        del movie["versions"]
        api("movie/1?moveFiles=true", movie, "PUT")
        for _ in range(150):
            if not old_path.exists() and len(list(destination.glob("*.mkv"))) == 4:
                break
            time.sleep(0.1)
        assert not old_path.exists() and api("movie/1")["path"] == str(destination)
        assert snapshot(api, db) == original
        print("Repeat rejected, scans, housekeeping, renames and folder move preserved all pairs", flush=True)

    with instance(fork, base) as api:
        assert snapshot(api, db) == original
        version = api(f"movieversion/{version['id']}")
        source = sample(sources, "Example.2020.Replacement", 2160, "purple", subtitle=False)
        command(api, "ManualImport", importMode="copy", files=[item(1, source, 2160, version)])
        replacement = snapshot(api, db)
        target = version["id"]
        assert replacement[target][0] != original[target][0]
        assert replacement[target][1:] == (digest(source), original[target][2])
        assert all(original[k] == replacement[k] for k in original if k != target)
        command(api, "RescanMovie", movieId=1)
        assert snapshot(api, db) == replacement
        with sqlite3.connect(db) as con:
            history = con.execute("SELECT MovieVersionId, MovieVersionLabel, Data FROM History "
                                  "WHERE MovieId=1 AND MovieVersionId IS NOT NULL AND EventType=3").fetchall()
        assert len(history) == 5, history
        assert any(row[0] == target and row[1] == version["label"] and
                   int(json.loads(row[2])["fileId"]) == replacement[target][0] for row in history)
        assert not list((base / "data" / "version-imports").glob("*.json"))
        assert not list(library.rglob(".radarr-*"))
        print("Restart and targeted replacement passed with three siblings unchanged", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("upstream", type=Path)
    parser.add_argument("fork", type=Path)
    parser.add_argument("--separate", action="store_true", help="import each copy individually")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="radarr-versions-") as directory:
        folder = Path(directory).resolve()
        try:
            main(folder, args.upstream, args.fork, args.separate)
        except Exception:
            print((folder / "server.log").read_text()[-4000:])
            raise
