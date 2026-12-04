import json, http.server, sys, re
PORT = int(sys.argv[1]); LOG = sys.argv[2]
ORG = f"http://127.0.0.1:{PORT}/demo-org"
PROJ = {"id": "6ce954b1-ce1f-45d1-b94d-e6bf2464ba2c", "name": "Demo Project", "state": "wellFormed", "visibility": "private", "revision": 11, "lastUpdateTime": "2026-11-02T09:12:44.31Z", "url": f"{ORG}/_apis/projects/6ce954b1-ce1f-45d1-b94d-e6bf2464ba2c"}
REPO = {"id": "3411ebc1-d5aa-464f-9615-0b527bc66719", "name": "demo-app", "url": f"{ORG}/6ce954b1-ce1f-45d1-b94d-e6bf2464ba2c/_apis/git/repositories/3411ebc1-d5aa-464f-9615-0b527bc66719", "project": PROJ, "defaultBranch": "refs/heads/main", "size": 482113, "remoteUrl": "https://demo-org@dev.azure.com/demo-org/Demo%20Project/_git/demo-app", "sshUrl": "git@ssh.dev.azure.com:v3/demo-org/Demo%20Project/demo-app", "webUrl": "https://dev.azure.com/demo-org/Demo%20Project/_git/demo-app", "isDisabled": False, "isInMaintenance": False}
ME = {"displayName": "Demo Owner", "url": "https://spsprodweu5.vssps.visualstudio.com/A0e1/_apis/Identities/0b7f1c35-5d2c-6a8e-9f40-2b1d3c4e5f60", "id": "0b7f1c35-5d2c-6a8e-9f40-2b1d3c4e5f60", "uniqueName": "owner@demo.invalid", "imageUrl": f"{ORG}/_api/_common/identityImage?id=0b7f1c35-5d2c-6a8e-9f40-2b1d3c4e5f60", "descriptor": "aad.MGI3ZjFjMzUtNWQyYy03YThlLTlmNDAtMmIxZDNjNGU1ZjYw"}
def pr(n, status):
    p = {"repository": REPO, "pullRequestId": n, "codeReviewId": n, "status": status, "createdBy": ME,
         "creationDate": "2026-12-04T10:15:02.4630913Z", "title": "T1 - First job (#41)", "description": "Drafted by the JidoTa code factory.",
         "sourceRefName": "refs/heads/factory/001-t1-first-job", "targetRefName": "refs/heads/main", "mergeStatus": "succeeded", "isDraft": True,
         "mergeId": "a2c6f1e5-7d0b-4c9e-8a43-5e2f1b6d9c07",
         "lastMergeSourceCommit": {"commitId": "5d1e0c3b9a7f2e4d6c8b0a1f3e5d7c9b2a4f6e8d", "url": f"{REPO['url']}/commits/5d1e0c3b9a7f2e4d6c8b0a1f3e5d7c9b2a4f6e8d"},
         "lastMergeTargetCommit": {"commitId": "9f8e7d6c5b4a3f2e1d0c9b8a7f6e5d4c3b2a1f0e", "url": f"{REPO['url']}/commits/9f8e7d6c5b4a3f2e1d0c9b8a7f6e5d4c3b2a1f0e"},
         "lastMergeCommit": {"commitId": "c3a9e1f7b5d2c8e4a6f0b2d4e6a8c0e2f4a6b8d0", "author": {"name": "Demo Owner", "email": "owner@demo.invalid", "date": "2026-12-04T10:15:03Z"}, "committer": {"name": "Demo Owner", "email": "owner@demo.invalid", "date": "2026-12-04T10:15:03Z"}, "comment": "Merge pull request %d from factory/001-t1-first-job into main" % n, "url": f"{REPO['url']}/commits/c3a9e1f7b5d2c8e4a6f0b2d4e6a8c0e2f4a6b8d0"},
         "reviewers": [], "url": f"{REPO['url']}/pullRequests/{n}", "supportsIterations": True,
         "artifactId": f"vstfs:///Git/PullRequestId/{PROJ['id']}%2f{REPO['id']}%2f{n}"}
    if status != "active":
        p["closedDate"] = "2026-12-05T08:40:19.1132658Z"; p["isDraft"] = False
    if status == "completed":
        p["closedBy"] = ME; p["completionQueueTime"] = "2026-12-05T08:40:18.8475471Z"
        p["completionOptions"] = {"mergeCommitMessage": "Merged PR %d: T1 - First job (#41)" % n, "squashMerge": True, "mergeStrategy": "squash", "transitionWorkItems": True, "autoCompleteIgnoreConfigIds": []}
    return p
LOCATIONS = [
    ("e81700f7-3be2-46de-8624-2eb35882fcaa", "Location", "ResourceAreas", "_apis/{resource}/{areaId}"),
    ("01a46dea-7d46-4d40-bc84-319e7c260d99", "git", "pullRequests", "{project}/_apis/git/pullRequests/{pullRequestId}"),
    ("9946fd70-0d40-406e-b686-b4744cbbcc37", "git", "pullRequests", "{project}/_apis/git/repositories/{repositoryId}/pullRequests/{pullRequestId}"),
    ("225f7195-f9c7-4d14-ab28-a83f7ff77e1f", "git", "repositories", "{project}/_apis/git/repositories/{repositoryId}"),
    ("0a637fcc-5370-4ce8-b0e8-98091f5f9482", "git", "pullRequestWorkItems", "{project}/_apis/git/repositories/{repositoryId}/pullRequests/{pullRequestId}/workitems"),
    ("72c7ddf8-2cdc-4f60-90cd-ab71c14a399b", "wit", "workItems", "{project}/_apis/wit/workItems/{id}"),
]
STATUS = {41: "active", 42: "completed", 43: "abandoned"}
class H(http.server.BaseHTTPRequestHandler):
    def reply(self, code, obj):
        body = json.dumps(obj).encode()
        self.send_response(code); self.send_header("Content-Type", "application/json; charset=utf-8; api-version=7.1"); self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
    def handle_any(self):
        n = int(self.headers.get("Content-Length", 0) or 0); data = self.rfile.read(n).decode() if n else ""
        with open(LOG, "a", encoding="utf-8") as f: f.write(json.dumps({"method": self.command, "path": self.path, "body": data}) + "\n")
        path = self.path.split("?")[0]
        if "ResourceAreas" in path:
            return self.reply(200, {"id": path.rstrip("/").split("/")[-1], "name": "area", "locationUrl": ORG})
        if path.endswith("/_apis/connectionData"):
            return self.reply(200, {"authenticatedUser": {"id": ME["id"], "providerDisplayName": "Demo Owner"}, "instanceId": "0e1d2c3b-4a59-4687-9a8b-7c6d5e4f3a2b", "locationServiceData": {"serviceOwner": "00025394-6065-48ca-87d9-7f5672854ef7", "defaultAccessMappingMoniker": "PublicAccessMapping", "lastChangeId": 1, "accessMappings": [{"displayName": "Public", "moniker": "PublicAccessMapping", "accessPoint": ORG + "/"}]}})
        if path.lower().endswith("/workitems"):
            return self.reply(200, {"value": [], "count": 0})
        m = re.search(r"/pullrequests/(\d+)$", path, re.I) or re.search(r"/pullRequests/(\d+)$", path)
        if m:
            pid = int(m.group(1)); p = pr(pid, STATUS.get(pid, "active"))
            if self.command == "PATCH":
                upd = json.loads(data or "{}"); p.update({k: v for k, v in upd.items() if k in ("title", "description", "status")})
            return self.reply(200, p)
        if re.search(r"/_apis/git/repositories/[^/]+/pullrequests$", path, re.I):
            if self.command == "POST":
                body = json.loads(data); p = pr(41, "active"); p["title"] = body.get("title"); p["description"] = body.get("description"); p["isDraft"] = body.get("isDraft", False)
                p.pop("lastMergeCommit", None); p["mergeStatus"] = "queued"
                return self.reply(201, p)
            q = self.path
            if "factory%2F001" in q or "factory/001" in q:
                return self.reply(200, {"value": [pr(41, "active")], "count": 1})
            return self.reply(200, {"value": [], "count": 0})
        if re.search(r"/_apis/git/repositories/[^/]+$", path, re.I):
            return self.reply(200, REPO)
        m = re.search(r"/_apis/wit/workitems/(\d+)$", path, re.I)
        if m:
            wid = int(m.group(1))
            return self.reply(200, {"id": wid, "rev": 7, "fields": {"System.Title": "Demo work item"}, "relations": [], "url": f"{ORG}/_apis/wit/workItems/{wid}"})
        return self.reply(404, {"message": "no route " + self.path, "typeKey": "NotFound"})
    def do_OPTIONS(self):
        n = int(self.headers.get("Content-Length", 0) or 0); self.rfile.read(n)
        with open(LOG, "a", encoding="utf-8") as f: f.write(json.dumps({"method": "OPTIONS", "path": self.path}) + "\n")
        locs = [{"id": i, "area": a, "resourceName": r, "routeTemplate": t, "resourceVersion": 1, "minVersion": "1.0", "maxVersion": "7.2", "releasedVersion": "7.1"} for i, a, r, t in LOCATIONS]
        self.reply(200, {"count": len(locs), "value": locs})
    do_GET = do_POST = do_PATCH = do_PUT = handle_any
http.server.HTTPServer(("127.0.0.1", PORT), H).serve_forever()
