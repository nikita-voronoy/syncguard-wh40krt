"""Linux maintainer build. No home directory, Git metadata, network or secrets in the build."""
from __future__ import annotations

import os
from pathlib import Path
import shutil
import stat
import subprocess
import tempfile

from release_candidate import DIST, FILES, distributions, has_nexus, require, sha256


def isolated(mounts, command):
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
        subprocess.run([*args, *map(str, mounts), "--", *command], check=True, stdin=subprocess.DEVNULL,
                       timeout=600, env={"PATH": "/usr/bin:/bin"})


def build(folder, source):
    game = Path(os.environ.get("RT_GAME_DIR", Path.home() /
                ".local/share/Steam/steamapps/common/Warhammer 40,000 Rogue Trader")).resolve()
    managed = "WH40KRT_Data/Managed"
    umm = "WH40KRT_Data/StreamingAssets/OwlcatUnityModManager.zip"
    require((game / managed / "Code.dll").is_file() and (game / umm).is_file(), "Set RT_GAME_DIR to the game folder")
    with tempfile.TemporaryDirectory() as tmp:
        copy = Path(tmp) / "src"
        shutil.copytree(folder, copy)
        # Neither edition may fall back to a tracked or previously built DLL.
        shutil.rmtree(copy / "dist")
        (copy / "NuGet.Config").write_text("<configuration><packageSources><clear /></packageSources></configuration>")
        steps = """
            dotnet run --project tests/SyncGuard.Logic.Tests -c Release
            python3 -m unittest discover -s tests -p 'test_*.py'
            dotnet build src/SyncGuard -c Release -t:Rebuild "-p:SourceRevisionId=$1"
        """
        if has_nexus(folder):
            steps += 'dotnet build src/SyncGuard -c Release -t:Rebuild "-p:SourceRevisionId=$1" -p:NexusEdition=true'
        isolated(["--bind", copy, "/build", "--ro-bind", game / managed, "/game/" + managed,
                  "--ro-bind", game / umm, "/game/" + umm, "--chdir", "/build"],
                 ["sh", "-ec", steps, "build", source])
        for dist in distributions(folder):
            for name in FILES:
                path = copy / dist / name
                require(path.resolve() == path and stat.S_ISREG(path.lstat().st_mode)
                        and 0 < path.stat().st_size <= 4 * 1024 * 1024, f"Invalid build output: {dist}/{name}")
                target = folder / dist / name
                if name == "Info.json":
                    require(target.read_bytes() == path.read_bytes(), f"Build changed the reviewed manifest in {dist}")
                else:
                    target.write_bytes(path.read_bytes())


def verify(folder, version, source):
    # Build the verifier separately from the compiler output. Only reviewed inputs are copied in.
    with tempfile.TemporaryDirectory() as tmp:
        copy = Path(tmp) / "verify"
        shutil.copytree(folder, copy)
        (copy / "NuGet.Config").write_text("<configuration><packageSources><clear /></packageSources></configuration>")
        mounts = ["--bind", copy, "/build", "--chdir", "/build"]
        command = ["dotnet", "run", "--project", "tools/SyncGuard.Pack", "-c", "Release", "--",
                   "verify", "/build", version, source]
        isolated(mounts, [*command, "payload"])
        if has_nexus(folder):
            isolated(mounts, [*command, "nexus"])
            isolated(mounts, ["python3", "tests/verify_nexus_packages.py", source])


def payload(folder, dist=DIST):
    return {name: (folder / dist / name).read_bytes() for name in FILES}


def fingerprints(files):
    return {name: sha256(data) for name, data in files.items()}


def candidate_fingerprints(folder):
    return {dist: fingerprints(payload(folder, dist)) for dist in distributions(folder)}
