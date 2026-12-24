"""Linux maintainer build. No home directory, Git metadata, network or secrets in the build."""
from __future__ import annotations

import os
from pathlib import Path
import shutil
import stat
import struct
import subprocess
import tempfile

from release_candidate import DIST, FILES, ROOT, UPDATE, require, sha256


def isolated(mounts, command, *, data=None):
    require(Path("/usr/bin/bwrap").is_file(), "Publishing requires bubblewrap on Linux")
    args = ["/usr/bin/bwrap", "--unshare-all", "--die-with-parent", "--new-session", "--clearenv",
            "--ro-bind", "/usr", "/usr", "--dev", "/dev", "--proc", "/proc", "--tmpfs", "/tmp"]
    for name in ("/lib", "/lib64", "/bin", "/etc/ld.so.cache", "/etc/localtime"):
        if Path(name).exists():
            args += ["--ro-bind", name, name]
    env = {"HOME": "/tmp", "PATH": "/usr/bin:/bin", "LANG": "C.UTF-8", "RT_GAME_DIR": "/game",
           "DOTNET_NOLOGO": "1", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1",
           "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_CLI_USE_MSBUILD_SERVER": "0",
           "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE": "true", "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false",
           "DisableTransitiveFrameworkReferenceDownloads": "true",
           "GIT_CONFIG_NOSYSTEM": "1", "GIT_CONFIG_GLOBAL": "/dev/null"}
    for name, value in env.items():
        args += ["--setenv", name, value]
    # NuGet resolves the current UID even in a clean, offline container.
    with tempfile.TemporaryDirectory() as tmp:
        users = Path(tmp) / "passwd"
        users.write_text(f"build:x:{os.getuid()}:{os.getgid()}:Build:/tmp:/bin/sh\n")
        args += ["--ro-bind", str(users), "/etc/passwd"]
        return subprocess.run([*args, *map(str, mounts), "--", *command], check=True, input=data,
                              stdin=subprocess.DEVNULL if data is None else None,
                              stdout=subprocess.PIPE if data is not None else None, timeout=600,
                              env={"PATH": "/usr/bin:/bin"}).stdout


def build(folder, source):
    game = Path(os.environ.get("RT_GAME_DIR", Path.home() /
                ".local/share/Steam/steamapps/common/Warhammer 40,000 Rogue Trader")).resolve()
    managed = "WH40KRT_Data/Managed"
    umm = "WH40KRT_Data/StreamingAssets/OwlcatUnityModManager.zip"
    require((game / managed / "Code.dll").is_file() and (game / umm).is_file(), "Set RT_GAME_DIR to the game folder")
    with tempfile.TemporaryDirectory() as tmp:
        copy = Path(tmp) / "src"
        shutil.copytree(folder, copy)
        # The tracked development DLL is never a fallback for a failed compilation.
        shutil.rmtree(copy / DIST)
        (copy / "NuGet.Config").write_text("<configuration><packageSources><clear /></packageSources></configuration>")
        isolated(["--bind", copy, "/build", "--ro-bind", game / managed, "/game/" + managed,
                  "--ro-bind", game / umm, "/game/" + umm, "--chdir", "/build"],
                 ["sh", "-ec", """
                    dotnet run --project tests/SyncGuard.Logic.Tests -c Release
                    python3 -m unittest discover -s tests -p 'test_*.py'
                    dotnet build src/SyncGuard -c Release -t:Rebuild "-p:SourceRevisionId=$1"
                 """, "build", source])
        for name in FILES:
            path = copy / DIST / name
            require(path.resolve() == path and stat.S_ISREG(path.lstat().st_mode)
                    and 0 < path.stat().st_size <= 4 * 1024 * 1024, f"Invalid build output: {name}")
            target = folder / DIST / name
            if name == "Info.json":
                require(target.read_bytes() == path.read_bytes(), "Build changed the reviewed manifest")
            else:
                target.write_bytes(path.read_bytes())


def verify(folder, version, source, signed=False):
    # Build the verifier separately from the compiler output. Only reviewed inputs are copied in.
    with tempfile.TemporaryDirectory() as tmp:
        copy = Path(tmp) / "verify"
        shutil.copytree(folder, copy)
        (copy / "NuGet.Config").write_text("<configuration><packageSources><clear /></packageSources></configuration>")
        isolated(["--bind", copy, "/build", "--chdir", "/build"],
                 ["dotnet", "run", "--project", "tools/SyncGuard.Pack", "-c", "Release", "--",
                  "verify", "/build", version, source, "signed" if signed else "payload"])


def payload(folder):
    return {name: (folder / DIST / name).read_bytes() for name in FILES}


def fingerprints(files):
    return {name: sha256(data) for name, data in files.items()}


def block(data):
    return struct.pack("<I", len(data)) + data


def sign(version, files, key):
    """Only the system OpenSSL process gets the PEM. No repository tool is mounted here."""
    require(tuple(files) == FILES, "Unexpected payload files")
    key = key.expanduser().resolve(strict=True)
    info = key.stat()
    require(stat.S_ISREG(info.st_mode) and info.st_uid == os.getuid() and not info.st_mode & 0o077,
            "The signing key must be a private file owned by you (mode 0600)")
    # SGUP1 framing from UpdatePackage.Body. The actual client parser verifies the result before upload.
    body = block(version.encode()) + struct.pack("<I", len(FILES))
    for name in FILES:
        body += block(name.encode()) + block(files[name])
    signature = isolated(["--ro-bind", key, "/private.pem", "--chdir", "/tmp"],
                         ["openssl", "dgst", "-sha256", "-sign", "/private.pem"], data=body)
    return b"SGUP1" + block(signature) + body


def approved_update(folder, version, source, approved, cache):
    files = payload(folder)
    require(fingerprints(files) == approved, "The approved files changed")
    if cache.exists():
        update = cache.read_bytes()
    else:
        key = Path(os.environ.get("SYNCGUARD_SIGNING_KEY", ROOT / "keys/update-signing.pem"))
        update = sign(version, files, key)
    (folder / DIST / UPDATE).write_bytes(update)
    verify(folder, version, source, signed=True)
    if not cache.exists():
        cache.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
        temporary = cache.with_suffix(".tmp")
        temporary.write_bytes(update)
        os.replace(temporary, cache)
    return update
