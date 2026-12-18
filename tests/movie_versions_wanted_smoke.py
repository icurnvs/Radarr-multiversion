"""Verify version-aware Wanted pages on throwaway SQLite, a loopback indexer and synthetic media.

    python3 tests/movie_versions_wanted_smoke.py _output/net10.0/Radarr
"""
import argparse
import tempfile
import time
from pathlib import Path

from movie_versions_search_smoke import add_provider, indexer, seed, versions
from movie_versions_smoke import command, digest, instance, sample


def prepare(base, binary, fixture):
    profiles, _ = seed(base, binary, fixture)
    with instance(binary, base) as api:
        qualities = {q["quality"]["name"]: q["quality"] for q in api("qualitydefinition")}
        profile = api(f"qualityprofile/{profiles['Ultra-HD']}")
        profile.update(upgradeAllowed=True, cutoff=qualities["Bluray-2160p"]["id"])
        api(f"qualityprofile/{profile['id']}", profile, "PUT")
        slots = versions(api, profiles)
        add_provider(api, "notification", "Webhook", {"url": fixture.base + "/notification"},
                     onGrab=True, onDownload=True, onUpgrade=True)
        files = []
        for key, height, quality, color in (("theatrical-hd", 1080, "Bluray-1080p", "green"),
                                            ("director-hd", 1080, "Bluray-1080p", "red"),
                                            ("director-uhd", 2160, "WEBDL-2160p", "blue")):
            slot = slots[key]
            source = sample(base, "Example.2020." + slot["cut"], height, color, subtitle=False)
            files.append(dict(movieId=1, path=str(source), languages=[{"id": 1, "name": "English"}],
                              quality={"quality": qualities[quality], "revision": {"version": 1}},
                              movieVersionId=slot["id"], movieVersionRevision=slot["revision"], expectedMovieFileId=0))
        command(api, "ManualImport", importMode="copy", files=files)
        return slots


def wanted(api, view, expected, monitored=True):
    url = f"wanted/{view}?pageSize=1&monitored={str(monitored).lower()}"
    result = api(url + "&page=1")
    assert result["totalRecords"] == int(bool(expected)), (view, result)
    assert not api(url + "&page=2")["records"]
    if expected:
        row, = result["records"]
        assert row["id"] == 1 and set(row["wantedVersionIds"]) == set(expected), row
        return row


def verify(base, binary, fixture):
    slots = prepare(base, binary, fixture)
    a, b, c, d = (s["id"] for s in slots.values())
    with instance(binary, base) as api:
        missing = wanted(api, "missing", [b])
        cutoff = wanted(api, "cutoff", [d])
        detail = api("movie/1")
        assert api("movieversion?movieId=1") == detail["versions"]
        for row in (missing, cutoff, api("movie")[0]):
            assert row["versions"] == detail["versions"] and row["statistics"] == detail["statistics"]
        assert next(v for v in detail["versions"] if v["id"] == d)["upgradeReason"]
        stats = detail["statistics"]
        assert stats["monitoredVersionCount"] == 4 and stats["availableMonitoredVersionCount"] == 3
        assert stats["missingVersionCount"] == stats["cutoffUnmetVersionCount"] == 1
        assert stats["movieFileCount"] == 3 and stats["unassignedFileCount"] == 0
        original = {f["id"]: digest(Path(f["path"])) for f in api("moviefile?movieId=1")}
        print("List, detail and both Wanted pages agree on a missing theatrical UHD and below-cutoff director's UHD", flush=True)

        def pause(version_id, paused):
            version = api(f"movieversion/{version_id}")
            version["monitored"] = not paused
            api(f"movieversion/{version_id}", version, "PUT")

        pause(d, True)
        wanted(api, "cutoff", [])
        wanted(api, "missing", [b])
        paused = api("movie/1")
        assert paused["statistics"]["monitoredVersionCount"] == 3
        assert paused["statistics"]["availableMonitoredVersionCount"] == 2
        assert paused["sizeOnDisk"] == detail["sizeOnDisk"] and paused["statistics"]["movieFileCount"] == 3
        for monitored in (False, True):
            movie = api("movie/1")
            movie["monitored"] = monitored
            api("movie/1", movie, "PUT")
            assert api("movie/1")["versions"] == paused["versions"]
            wanted(api, "missing", [b] if monitored else [])
            if not monitored:
                wanted(api, "missing", [b], monitored=False)
        pause(d, False)
        wanted(api, "cutoff", [d])
        print("Parent pause and resume preserved child settings, physical file count and bytes", flush=True)

        command(api, "MoviesSearch", movieIds=[1], movieVersionIds=missing["wantedVersionIds"])
        assert fixture.grabs == ["theatrical-uhd"], fixture.grabs
        for _ in range(50):
            grabs = [n for n in fixture.notifications if n["eventType"] == "Grab"]
            if grabs:
                break
            time.sleep(0.1)
        grab, = grabs
        assert grab["movie"]["id"] == 1 and len(grab["movie"]["versions"]) == 4
        assert grab["movieVersion"]["id"] == b and grab["movieVersion"]["resolution"] == 2160
        assert grab["movieVersion"]["label"] == slots["theatrical-uhd"]["label"]
        print("Grab webhook preserved the movie ID and identified the selected version", flush=True)
        wanted(api, "cutoff", [d])
        assert {f["id"]: digest(Path(f["path"])) for f in api("moviefile?movieId=1")} == original
        print("Searching the selected Missing row grabbed only theatrical UHD and preserved every file", flush=True)

        target = api(f"movieversion/{a}")
        api(f"movieversion/{a}/file?movieFileId={target['movieFileId']}&revision={target['revision']}", method="DELETE")
        wanted(api, "missing", [a, b])
        changed = api("movie/1")["statistics"]
        assert changed["unassignedFileCount"] == 1 and changed["movieFileCount"] == 3
        assert changed["missingVersionCount"] == 2 and changed["availableMonitoredVersionCount"] == 2
        assert changed["sizeOnDisk"] == stats["sizeOnDisk"]
        print("Two missing versions share one movie row and the unassigned file is counted separately", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("fork", type=Path)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="radarr-wanted-") as directory, indexer() as fixture:
        folder = Path(directory).resolve()
        try:
            verify(folder, args.fork, fixture)
        except Exception:
            print((folder / "server.log").read_text()[-4000:])
            raise
