"""Offline acceptance test using a built Radarr, Python 3 and ffmpeg on PATH.

Run from the repository root with the runtime selected for that build, for example

    python3 tests/movie_versions_search_smoke.py _output/net10.0/Radarr

Use --completion-only or --rss-only to run one tracked-download scenario. All indexer
and client responses are synthetic. The test binds loopback ports, starts Radarr
with disposable SQLite libraries and removes those libraries when it exits.
"""
import argparse
import json
import sqlite3
import subprocess
import tempfile
import threading
import time
from contextlib import contextmanager
from email.utils import formatdate
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

from movie_versions_smoke import command, digest, instance, sample


RELEASES = {
    "theatrical-hd": "Example.2020.Theatrical.1080p.BluRay.x264-FIXTURE",
    "theatrical-uhd": "Example.2020.Theatrical.2160p.BluRay.x265-FIXTURE",
    "director-hd": "Example.2020.Directors.Cut.1080p.BluRay.x264-FIXTURE",
    "director-uhd": "Example.2020.Directors.Cut.2160p.BluRay.x265-FIXTURE",
    "unlabelled": "Example.2020.2160p.BluRay.x265-FIXTURE",
    "conflicting": "Example.2020.Theatrical.Directors.Cut.1080p.BluRay.x264-FIXTURE",
}
CAPS = b"""<?xml version="1.0" encoding="UTF-8"?>
<caps><server version="1.0" title="Fixture"/><limits max="100" default="100"/>
<searching><search available="yes" supportedParams="q"/>
<movie-search available="yes" supportedParams="q,tmdbid,imdbid"/></searching>
<categories><category id="2000" name="Movies"/></categories></caps>"""


@contextmanager
def indexer():
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_GET(self):
            url = urlsplit(self.path)
            params = parse_qs(url.query)
            if "mode" in params:
                mode = params["mode"][0]
                responses = {
                    "version": {"version": "4.5.0"},
                    "get_config": {"config": {"misc": {"complete_dir": str(self.server.completed)},
                                              "categories": [{"name": "movies", "dir": ""}]}},
                    "fullstatus": {"status": {"completedir": str(self.server.completed)}},
                    "queue": {"queue": {"paused": False, "slots": self.server.queue}},
                    "history": {"history": {"slots": self.server.history}},
                }
                self.send(json.dumps(responses[mode]).encode(), "application/json")
            elif url.path == "/api" and params.get("t") == ["caps"]:
                self.send(CAPS)
            elif url.path == "/api":
                self.server.searches.append(params)
                items = []
                search = any(k in params for k in ("q", "tmdbid", "imdbid"))
                for key, title in self.server.releases.items():
                    if not search and self.server.feed is not None and key not in self.server.feed:
                        continue
                    size = (18 if "2160p" in title else 8) * 1024**3
                    link = f"{self.server.base}/nzb/{key}"
                    published = formatdate(self.server.published.get(key), usegmt=True)
                    items.append(f"""<item><title>{title}</title><guid isPermaLink="true">{link}</guid>
                        <link>{link}</link><pubDate>{published}</pubDate>
                        <category>Movies</category><enclosure url="{link}" length="{size}" type="application/x-nzb"/>
                        <newznab:attr name="category" value="2000"/><newznab:attr name="size" value="{size}"/>
                        <newznab:attr name="tmdbid" value="10000001"/></item>""")
                self.send(f"""<?xml version="1.0" encoding="UTF-8"?>
                    <rss version="2.0" xmlns:newznab="http://www.newznab.com/DTD/2010/feeds/attributes/">
                    <channel><title>Local Newznab</title><link>{self.server.base}</link>
                    <description>Offline test</description><newznab:response offset="0" total="{len(items)}"/>
                    {''.join(items)}</channel></rss>""".encode())
            elif url.path.startswith("/nzb/") and url.path[5:] in self.server.releases:
                key = url.path[5:]
                self.server.grabs.append(key)
                self.send(f"""<?xml version="1.0" encoding="UTF-8"?>
                    <nzb xmlns="http://www.newzbin.com/DTD/2003/nzb"><file subject="{key}" poster="test" date="1">
                    <groups><group>fixture</group></groups><segments>
                    <segment bytes="1" number="1">synthetic@localhost.invalid</segment>
                    </segments></file></nzb>""".encode(), "application/x-nzb")
            else:
                self.send_error(404)

        def do_POST(self):
            if self.path == "/notification":
                self.server.notifications.append(json.loads(self.rfile.read(int(self.headers["Content-Length"]))))
                self.send(b"{}", "application/json")
                return
            if parse_qs(urlsplit(self.path).query).get("mode") != ["addfile"]:
                self.send_error(404)
                return
            body = self.rfile.read(int(self.headers["Content-Length"]))
            key = next(k for k in self.server.releases if f'subject="{k}"'.encode() in body)
            job_id = f"fixture-{key}"
            self.server.queue.append(dict(nzo_id=job_id, filename=self.server.releases[key], cat="movies",
                                          status="Downloading", mb=1000, mbleft=500, timeleft="0:01:00"))
            self.send(json.dumps({"status": True, "nzo_ids": [job_id]}).encode(), "application/json")

        def send(self, body, content_type="application/xml"):
            self.send_response(200)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

    with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
        server.base = f"http://127.0.0.1:{server.server_port}"
        server.releases = dict(RELEASES)
        server.feed = None
        server.published = {}
        server.notifications = []
        server.grabs = []
        server.searches = []
        server.queue = []
        server.history = []
        server.completed = None
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            yield server
        finally:
            server.shutdown()
            worker.join()


def add_provider(api, kind, implementation, fields, **options):
    schema = next(s for s in api(f"{kind}/schema") if s["implementation"] == implementation)
    schema.update(name=f"Fixture {implementation}", **options)
    for field in schema["fields"]:
        if field["name"] in fields:
            field["value"] = fields[field["name"]]
    return api(kind, schema)


def seed(base, binary, fixture, tracked=False):
    library, nzbs, watch = (base / name for name in ("library", "nzbs", "watch"))
    for path in (library, nzbs, watch):
        path.mkdir()
    with instance(binary, base) as api:
        assert not api("movie")
        profiles = {p["name"]: p["id"] for p in api("qualityprofile")}
        api("rootfolder", {"path": str(library)})
        if tracked:
            fixture.completed = watch
            profile = api(f"qualityprofile/{profiles['HD-1080p']}")
            profile["upgradeAllowed"] = True
            api(f"qualityprofile/{profile['id']}", profile, "PUT")
            add_provider(api, "downloadclient", "Sabnzbd",
                         {"host": "127.0.0.1", "port": fixture.server_port, "apiKey": "fixture", "movieCategory": "movies"},
                         enable=True, priority=1, removeCompletedDownloads=False, removeFailedDownloads=False)
        else:
            add_provider(api, "downloadclient", "UsenetBlackhole",
                         {"nzbFolder": str(nzbs), "watchFolder": str(watch)}, enable=True, priority=1)
        add_provider(api, "indexer", "Newznab", {"baseUrl": fixture.base, "categories": [2000], "apiKey": "test"},
                     enableRss=False, enableAutomaticSearch=True, enableInteractiveSearch=True, priority=1)

    db = base / "data" / "radarr.db"
    with sqlite3.connect(db) as con:
        con.execute("""INSERT INTO MovieMetadata
            (Id, TmdbId, Title, SortTitle, CleanTitle, OriginalTitle, CleanOriginalTitle, OriginalLanguage,
             Status, Images, Genres, Recommendations, Runtime, Year, Ratings, Keywords, LastInfoSync)
            VALUES (1, 10000001, 'Example', 'example', 'example', 'Example', 'example', 1,
                    3, '[]', '[]', '[]', 90, 2020, '{}', '[]', CURRENT_TIMESTAMP)""")
        con.execute("""INSERT INTO Movies
            (Id, Path, MovieMetadataId, Monitored, QualityProfileId, Added, Tags, MovieFileId, MinimumAvailability)
            VALUES (1, ?, 1, 1, ?, CURRENT_TIMESTAMP, '[]', 0, 0)""",
                    (str(library / "Example"), profiles["HD-1080p"]))
        con.execute("""INSERT INTO MovieVersions (MovieId, Label, QualityProfileId, IsDefault)
                       VALUES (1, 'Default', ?, 1)""", (profiles["HD-1080p"],))
    return profiles, db


def versions(api, profiles):
    first = api("movieversion?movieId=1")[0]
    result = {}
    for key in list(RELEASES)[:4]:
        cut = "Theatrical" if key.startswith("theatrical") else "Director's Cut"
        uhd = key.endswith("-uhd")
        height = 2160 if uhd else 1080
        row = dict(movieId=1, label=f"{cut} {height}p", cut=cut, resolution=height, monitored=True,
                   qualityProfileId=profiles["Ultra-HD" if uhd else "HD-1080p"])
        if result:
            result[key] = api("movieversion", row)
        else:
            result[key] = api(f"movieversion/{first['id']}", {**first, **row}, "PUT")
    return result


def run(base, binary, fixture):
    profiles, db = seed(base, binary, fixture)
    with instance(binary, base) as api:
        slots = versions(api, profiles)
        results = api("release?movieId=1")
        by_title = {r["title"]: r for r in results}
        summary = [(r["title"], r.get("movieVersionId"), r.get("rejections")) for r in results]
        assert set(by_title) == set(RELEASES.values()), (summary, fixture.searches)
        for key, slot in slots.items():
            release = by_title[RELEASES[key]]
            assert release["approved"] and release["downloadAllowed"], summary
            assert release["movieVersionId"] == slot["id"] and release["movieVersionRevision"] == slot["revision"], summary
        for key in ("unlabelled", "conflicting"):
            row = by_title[RELEASES[key]]
            assert row["rejected"] and not row["downloadAllowed"] and not row.get("movieVersionId"), summary
        print("Matched four cuts and resolutions, rejected missing and conflicting cut evidence", flush=True)

        target = slots["director-uhd"]
        selected = by_title[RELEASES["director-uhd"]]
        other = slots["theatrical-hd"]
        query = f"release?movieId=1&movieVersionId={other['id']}&movieVersionRevision={other['revision']}"
        rows = api(query)
        assert [r["title"] for r in rows if r["approved"]] == [RELEASES["theatrical-hd"]]
        # A second interactive search for a sibling must not invalidate the first selection.
        grabbed = api("release", selected)
        assert grabbed["movieVersionId"] == target["id"]
        assert fixture.grabs == ["director-uhd"], fixture.grabs
        print("Interactive grab retained the original UHD target across a second search", flush=True)
        fixture.releases.pop("director-uhd")
        command(api, "MoviesSearch", movieIds=[1])
        assert sorted(fixture.grabs) == sorted(slots), fixture.grabs
        assert {p.stem for p in (base / "nzbs").glob("*.nzb")} == {RELEASES[k] for k in slots}
        print("Automatic search grabbed all three remaining versions independently", flush=True)

    with instance(binary, base) as api:
        expected = {(s["id"], s["revision"], RELEASES[key]) for key, s in slots.items()}
        with sqlite3.connect(db) as con:
            stored = con.execute("SELECT MovieVersionId, MovieVersionRevision, SourceTitle FROM History "
                                 "WHERE MovieId=1 AND EventType=1").fetchall()
        assert len(stored) == 4 and set(stored) == expected, stored
        assert {s["id"] for s in api("movieversion?movieId=1")} == {s["id"] for s in slots.values()}
        print("Restart preserved all four version IDs, revisions and original release titles", flush=True)


def completed_job(fixture, key, color, height=1080):
    # Sparse frames and silent audio keep the file small while the real sample
    # detector and ffprobe see eleven minutes of media with a valid audio track.
    title = fixture.releases[key]
    folder = fixture.completed / title
    folder.mkdir()
    quality = "WEB-DL" if "WEB-DL" in title else "BluRay"
    path = folder / f"Example.2020.{height}p.{quality}.mkv"
    size = f"{height * 16 // 9}x{height}"
    subprocess.run(["ffmpeg", "-loglevel", "error", "-f", "lavfi", "-i", f"color=c={color}:s={size}:r=1/60:d=660",
                    "-f", "lavfi", "-i", "anullsrc=r=8000:cl=mono", "-t", "660", "-c:v", "libx264",
                    "-preset", "ultrafast", "-threads", "2", "-c:a", "aac", "-b:a", "16k", str(path)], check=True)
    fixture.history.append(dict(nzo_id="fixture-" + key, name=title, category="movies", status="Completed",
                                storage=str(folder), bytes=path.stat().st_size, fail_message=""))
    return path, digest(path)


def complete(base, binary, fixture):
    # Blackhole has no download ID at grab time. Use a second isolated library and a
    # loopback SABnzbd API for the stable client IDs needed to test restart and replay.
    base.mkdir()
    fixture.releases = {k: RELEASES[k] for k in ("theatrical-hd", "director-uhd")}
    fixture.releases["theatrical-hd"] = fixture.releases["theatrical-hd"].replace("BluRay", "WEB-DL")
    profiles, db = seed(base, binary, fixture, tracked=True)
    with instance(binary, base) as api:
        slots = versions(api, profiles)
        command(api, "MoviesSearch", movieIds=[1])
        assert {job["nzo_id"] for job in fixture.queue} == {"fixture-" + key for key in fixture.releases}, fixture.queue
        command(api, "RefreshMonitoredDownloads")
        queued = {r["downloadId"]: r["movieVersionId"] for r in api("queue?pageSize=20")["records"]}
        assert queued == {"fixture-" + k: slots[k]["id"] for k in fixture.releases}, queued
        print("Two in-flight jobs retained independent queue targets", flush=True)

    original = {key: completed_job(fixture, key, "blue") for key in fixture.releases}
    fixture.queue.clear()

    def refresh(api):
        command(api, "RefreshMonitoredDownloads")
        command(api, "ProcessMonitoredDownloads")

    with instance(binary, base) as api:
        refresh(api)
        files = api("moviefile?movieId=1")
        queue = api("queue?pageSize=20")["records"]
        assert len(files) == 1 and files[0]["movieVersionId"] == slots["theatrical-hd"]["id"], (files, queue)
        assert files[0]["quality"]["quality"]["name"] == "WEBDL-1080p", files[0]["quality"]
        assert digest(Path(files[0]["path"])) == original["theatrical-hd"][1]
        wrong_file, wrong_digest = original["director-uhd"]
        assert digest(wrong_file) == wrong_digest
        assert any(r["downloadId"] == "fixture-director-uhd" and r["trackedDownloadState"] == "importBlocked"
                   for r in queue), queue
        print("After restart, theatrical HD imported and the conflicting director's UHD download was held", flush=True)

    with instance(binary, base) as api:
        refresh(api)
        assert [(f["id"], f["movieVersionId"]) for f in api("moviefile?movieId=1")] == [
            (files[0]["id"], slots["theatrical-hd"]["id"])]
        assert digest(wrong_file) == wrong_digest
        with sqlite3.connect(db) as con:
            rows = con.execute("SELECT MovieVersionId, DownloadId FROM History WHERE EventType=3").fetchall()
            assert rows == [(slots["theatrical-hd"]["id"], "fixture-theatrical-hd")], rows
            grabs = con.execute("SELECT DISTINCT DownloadId, MovieVersionId FROM DownloadHistory").fetchall()
            assert set(grabs) == {("fixture-" + k, slots[k]["id"]) for k in fixture.releases}, grabs
        print("Replaying the same completed jobs imported no duplicates and left the conflicting file intact", flush=True)

        # A second cut uses the same HD profile. It must survive the theatrical upgrade.
        sibling = slots["director-hd"]
        sibling_source = sample(base, "Example.2020.Directors.Cut", 1080, "green", subtitle=False)
        bluray = next(q["quality"] for q in api("qualitydefinition") if q["quality"]["name"] == "Bluray-1080p")
        command(api, "ManualImport", importMode="copy", files=[dict(
            movieId=1, path=str(sibling_source), languages=[{"id": 1, "name": "English"}],
            quality={"quality": bluray, "revision": {"version": 1}}, movieVersionId=sibling["id"],
            movieVersionRevision=sibling["revision"], expectedMovieFileId=0)])
        before = {f["movieVersionId"]: f for f in api("moviefile?movieId=1")}
        assert len(before) == 2
        fixture.releases = {"upgrade": RELEASES["theatrical-hd"].replace("FIXTURE", "UPGRADE")}
        command(api, "MoviesSearch", movieIds=[1])
        assert [job["nzo_id"] for job in fixture.queue] == ["fixture-upgrade"], api("release?movieId=1")
        _, expected_digest = completed_job(fixture, "upgrade", "red")
        fixture.queue.clear()
        refresh(api)
        after = {f["movieVersionId"]: f for f in api("moviefile?movieId=1")}
        target = slots["theatrical-hd"]["id"]
        assert after.keys() == before.keys()
        assert after[target]["id"] != before[target]["id"], api("queue?pageSize=20")
        assert after[target]["quality"]["quality"]["name"] == "Bluray-1080p"
        assert digest(Path(after[target]["path"])) == expected_digest
        assert after[sibling["id"]]["id"] == before[sibling["id"]]["id"]
        assert digest(Path(after[sibling["id"]]["path"])) == digest(sibling_source)
        assert digest(wrong_file) == wrong_digest
        print("Automatic WEB-DL to Blu-ray upgrade replaced only theatrical HD and preserved the other cut", flush=True)


def rss_retry(base, binary, fixture):
    base.mkdir()
    active, delayed, failed, replacement = "theatrical-hd", "theatrical-uhd", "director-uhd", "retry-uhd"
    fixture.history.clear()
    fixture.queue.clear()
    fixture.grabs.clear()
    fixture.releases = {k: RELEASES[k] for k in (active, failed)}
    fixture.published = {k: time.time() - 7200 for k in (active, failed, replacement, "director-hd")}
    profiles, db = seed(base, binary, fixture, tracked=True)

    def pending():
        with sqlite3.connect(db) as con:
            return con.execute("SELECT MovieVersionId, MovieVersionRevision, Title FROM PendingReleases "
                               "WHERE MovieId=1 AND Reason=0").fetchall()

    with instance(binary, base) as api:
        slots = versions(api, profiles)
        command(api, "MoviesSearch", movieIds=[1])
        command(api, "RefreshMonitoredDownloads")
        assert sorted(fixture.grabs) == sorted([active, failed]), fixture.grabs
        fixture.releases[delayed] = RELEASES[delayed]
        fixture.feed = {delayed}
        fixture.published[delayed] = time.time() - 60
        delay = api("delayprofile/1")
        delay.update(usenetDelay=60, bypassIfHighestQuality=False, bypassIfAboveCustomFormatScore=False)
        api("delayprofile/1", delay, "PUT")
        provider = api("indexer")[0]
        provider["enableRss"] = True
        api(f"indexer/{provider['id']}", provider, "PUT")
        command(api, "RssSync")
        expected_pending = [(slots[delayed]["id"], slots[delayed]["revision"], RELEASES[delayed])]
        assert pending() == expected_pending, (pending(), fixture.searches, api("queue?pageSize=20"))
        print("RSS delayed theatrical UHD while theatrical HD and director's UHD were downloading", flush=True)

    # The Usenet client reports failure during the restart. The search result also
    # offers an eligible, missing HD cut to catch retries that accidentally fan out.
    fixture.queue[:] = [job for job in fixture.queue if job["nzo_id"] == "fixture-" + active]
    fixture.history.append(dict(nzo_id="fixture-" + failed, name=RELEASES[failed], category="movies",
                                status="Failed", storage=str(fixture.completed / "failed"), bytes=0,
                                fail_message="Synthetic failed download"))
    fixture.releases[replacement] = RELEASES[failed].replace("FIXTURE", "RETRY")
    fixture.releases["director-hd"] = RELEASES["director-hd"]
    with instance(binary, base) as api:
        command(api, "RefreshMonitoredDownloads")
        command(api, "ProcessMonitoredDownloads")
        for _ in range(120):
            if any(job["nzo_id"] == "fixture-" + replacement for job in fixture.queue):
                break
            time.sleep(0.1)
        assert sorted(fixture.grabs) == sorted([active, failed, replacement]), (fixture.grabs, fixture.searches, api("queue?pageSize=20"))
        command(api, "RefreshMonitoredDownloads")
        fixture.feed = {delayed, active, replacement}
        for _ in range(2):
            command(api, "RssSync")
        assert pending() == expected_pending, pending()
        assert sorted(fixture.grabs) == sorted([active, failed, replacement]), fixture.grabs
        with sqlite3.connect(db) as con:
            events = con.execute("SELECT EventType, DownloadId, MovieVersionId, MovieVersionRevision FROM History "
                                 "WHERE MovieId=1 AND EventType IN (1,4)").fetchall()
        expected = [(1, "fixture-" + k, slots[k]["id"], slots[k]["revision"]) for k in (active, failed)]
        expected.extend((event, "fixture-" + k, slots[failed]["id"], slots[failed]["revision"])
                        for event, k in ((4, failed), (1, replacement)))
        assert sorted(events) == sorted(expected), events
        print("Restart retried only the failed director's UHD version and two RSS replays created no duplicates", flush=True)

        delay["usenetDelay"] = 0
        api("delayprofile/1", delay, "PUT")
        command(api, "RssSync")
        assert not pending(), pending()
        assert sorted(fixture.grabs) == sorted([active, failed, replacement, delayed]), fixture.grabs
        command(api, "RefreshMonitoredDownloads")
        command(api, "RssSync")
        assert sorted(fixture.grabs) == sorted([active, failed, replacement, delayed]), fixture.grabs
        print("Releasing the RSS delay grabbed theatrical UHD once without disturbing the active HD job", flush=True)

        # Finish the newest job first. Check the owner and bytes again after each sibling arrives.
        completed = {}
        for key, owner, color, height in ((delayed, delayed, "red", 2160),
                                          (replacement, failed, "green", 2160),
                                          (active, active, "blue", 1080)):
            fixture.queue[:] = [job for job in fixture.queue if job["nzo_id"] != "fixture-" + key]
            _, expected_hash = completed_job(fixture, key, color, height)
            completed[slots[owner]["id"]] = expected_hash
            command(api, "RefreshMonitoredDownloads")
            command(api, "ProcessMonitoredDownloads")
            stored = {f["movieVersionId"]: digest(Path(f["path"])) for f in api("moviefile?movieId=1")}
            assert stored == completed, (stored, completed, api("queue?pageSize=20"))

        assert not fixture.queue
        assert sorted(fixture.grabs) == sorted([active, failed, replacement, delayed]), fixture.grabs
        print("Three out-of-order completions preserved the correct file hashes for both cuts and resolutions", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("fork", type=Path)
    scenario = parser.add_mutually_exclusive_group()
    scenario.add_argument("--completion-only", action="store_true", help="only run completion and upgrade")
    scenario.add_argument("--rss-only", action="store_true", help="only run RSS delay and failed-download retry")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="radarr-search-") as directory, indexer() as fixture:
        root = Path(directory).resolve()
        try:
            if not args.completion_only and not args.rss_only:
                run(root, args.fork, fixture)
            if not args.rss_only:
                complete(root / "completion", args.fork, fixture)
            if not args.completion_only:
                rss_retry(root / "rss", args.fork, fixture)
        except Exception:
            log = next((p / "server.log" for p in (root / "rss", root / "completion", root) if p.exists()), None)
            if log and log.exists():
                print(log.read_text()[-5000:])
            raise
