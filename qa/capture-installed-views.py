"""Capture actual packaged app pages using disposable synthetic profiles; PNG review required."""
import json, os, signal, sqlite3, subprocess, sys, time
from pathlib import Path

root=Path(sys.argv[1]).resolve()
exe=Path(sys.argv[2]).resolve(strict=True)
evidence=Path(sys.argv[3]).resolve()
assert root.parent==Path(os.environ["RUNNER_TEMP"]).resolve() and not root.exists()
root.mkdir(mode=0o700)
evidence.mkdir(parents=True, exist_ok=True)
for name in ("home","config","data","cache","sources"):
    (root/name).mkdir(mode=0o700)
diag=root/"data/VaultSync/product-diagnostics"
diag.mkdir(parents=True,mode=0o700)
for name in ("consent-v1","consent-beta-v2"):
    (diag/name).write_text("0")
    (diag/name).chmod(0o600)
settings=root/"config/appsettings.json"
db=root/"fixture.db"
env=dict(os.environ,HOME=str(root/"home"),XDG_CONFIG_HOME=str(root/"config"),XDG_DATA_HOME=str(root/"data"),XDG_CACHE_HOME=str(root/"cache"),VAULTSYNC_CONFIG_DIR=str(root/"config"),APPIMAGE_EXTRACT_AND_RUN="1",LANG="C.UTF-8")
data={"DbPath":str(db),"ProjectsRoot":str(root/"sources"),"LastView":"Guide","ResumeLastSession":True,"Advanced":{"Language":"en","HasSeenOnboarding":True,"LastWhatsNewVersion":"1.9.0-beta.3","CheckUpdates":False,"CrashReportAssistanceEnabled":False},"Backups":{"EnableAutoBackups":False,"EnableMetadataSync":False,"AutoImportMetadata":False},"Behavior":{"LaunchOnLogin":False,"ShowTrayIcon":False,"RunInBackground":False,"EnableSystemNotifications":False}}
def save():
    settings.write_text(json.dumps(data)); settings.chmod(0o600)
def x(*args):
    p=subprocess.run(["xdotool",*args],capture_output=True,text=True,timeout=5)
    return p.stdout.strip() if p.returncode==0 else ""
def window(p):
    until=time.monotonic()+60
    while time.monotonic()<until:
        assert p.poll() is None,"app exited"
        for win in x("search","--onlyvisible","--name","^VaultSync$").splitlines():
            try:
                pid=int(x("getwindowpid",win))
                if os.getpgid(pid)==p.pid: return win
            except (ValueError,ProcessLookupError,PermissionError): pass
        time.sleep(.5)
    raise RuntimeError("no owned visible app window")
def shot(win,name):
    path=evidence/(name+".png")
    subprocess.run(["import","-window",win,str(path)],check=True,timeout=20)
    assert path.stat().st_size>1000
def capture(page,attempt,scroll=False):
    data["LastView"]=page; save()
    with (evidence/(page+"-"+attempt+".log")).open("w") as log:
        p=subprocess.Popen([str(exe)],env=env,start_new_session=True,stdout=log,stderr=subprocess.STDOUT)
        try:
            win=window(p); time.sleep(4)
            assert p.poll() is None
            shot(win,page+"-"+attempt+"-top")
            if scroll:
                x("mousemove","--window",win,"900","650")
                for i in range(8):
                    x("click","--repeat","6","--delay","120","5")
                    time.sleep(.4)
                    shot(win,page+"-"+attempt+"-scroll-"+str(i))
            else:
                # At 1200x800 the second project lies below the first card.
                # Filter via the actual search field, then click the visible result.
                x("mousemove","--window",win,"430","482")
                x("click","1")
                x("key","ctrl+a")
                x("type","Remote acceptance")
                time.sleep(2)
                x("mousemove","--window",win,"463","565")
                x("click","1")
                time.sleep(2)
                shot(win,page+"-"+attempt+"-imported")
            assert p.poll() is None
        finally:
            try: os.killpg(p.pid,signal.SIGTERM)
            except ProcessLookupError: pass
            try: p.wait(timeout=10)
            except subprocess.TimeoutExpired:
                try: os.killpg(p.pid,signal.SIGKILL)
                except ProcessLookupError: pass
                p.wait(timeout=10)
    # No visual assertions are made by this capture-only script.
    print(page,attempt,"captured")
capture("Guide","first",True)
assert db.exists(),"isolated app database missing"
capture("Guide","restart",True)
local=root/"sources/Local"
local.mkdir()
with sqlite3.connect(db) as c:
    assert c.execute("select count(*) from projects").fetchone()[0]==0
    c.executemany("insert into projects(external_id,is_imported,needs_restore,name,root_path,preset,created_utc) values(?,?,?,?,?,?,?)",[
        ("qa-remote",1,1,"Remote acceptance","","generic","2026-12-11T00:00:00Z"),
        ("qa-local",0,0,"Local acceptance",str(local),"generic","2026-12-11T00:00:00Z")])
capture("Projects","first")
capture("Projects","restart")
with sqlite3.connect(db) as c:
    rows=c.execute("select external_id,is_imported,root_path from projects order by external_id").fetchall()
assert rows==[("qa-local",0,str(local)),("qa-remote",1,"")],rows
(evidence/"capture-receipt.json").write_text(json.dumps({"package":exe.name,"source":os.environ["EXACT_SHA"],"images":[p.name for p in sorted(evidence.glob("*.png"))],"review":"pending visual review","fixtureOriginPreserved":True},indent=2))
