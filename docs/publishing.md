# Publishing SyncGuard

The owner releases reviewed changes from a clean Linux checkout of `main`. Multiple merged changes can go into one release. Players continue to use [GitHub Releases](https://github.com/nikita-voronoy/syncguard-wh40krt/releases) or the in-game updater.

## Normal release

1. Review and merge the code PRs. Update the local checkout to the current `main`. Make sure the game libraries match the intended game version.
2. Run `./release publish`. It builds in a temporary directory, runs the logic and release tests, checks the DLL version and source revision, and verifies PDB source hashes, translations and the manifest.
3. Review the version, commit, notes and checksums. The temporary folder printed by the command contains the actual files for a local game check. Press Enter to cancel, or type the exact confirmation shown. **Approval authorizes those bytes for installation, including lobby transfers.**
4. The command reserves a branch, signs locally, verifies the result with the client reader, uploads the update to a GitHub draft and starts [Release](https://github.com/nikita-voronoy/syncguard-wh40krt/actions/workflows/release.yml). Once it returns the run link, the publishing machine can go offline.
5. The job checks provenance and the signed update, builds the EXE and ZIP, compares their payloads, verifies uploaded bytes and publishes the draft. It checks the tag and files again after publication. A failed check blocks publication. An error after the publish request requires reconciliation before retrying.

Use `./release check` on any clean review branch to exercise the offline build with its current development version. It makes no GitHub calls and uses no signing key. It does not reserve a version or install anything. Ordinary `dotnet build` also leaves the key alone.

## One-time setup

- Install Git, Python 3.10+, .NET SDK 10, OpenSSL and Bubblewrap. The release machine needs Linux user namespaces, the system tools under `/usr`, and a local copy of Rogue Trader. Set `RT_GAME_DIR` if the default Steam game directory is different. Windows and Steam Deck players do not need this toolchain.
- Use the original repository as `origin`. Git needs push access for branch creation. The owner also needs GitHub API access through `gh auth login` or `GH_TOKEN` restricted to this repository with Contents and Actions read/write. Do not paste tokens into arguments, commits, workflow inputs or issue reports.
- Keep the **existing** RSA signing key on the signing machine, owned by your account with mode `0600`. Set `SYNCGUARD_SIGNING_KEY` to its absolute path outside the checkout, or use the existing ignored `keys/update-signing.pem`. Keep an encrypted offline backup. Changing the public key breaks trust with installed clients. Never put the PEM in Actions.
- Protect `main` with PRs and both CI checks. For `rc/*`, apply a ruleset restricting creation to the repository administrator and a separate ruleset forbidding updates, force pushes and deletions without bypass. This also protects retirement markers. The publisher checks for all four active rules. Review bypass permissions in the repository settings. Protect `v*` tags against changes and deletion. Keep the publisher able to create new tags.
- The existing 0.8.0 candidate has its own offline signature. Finish the 0.8.0 release before switching to this workflow. The command refuses to sign a different build for a version that already has a tracked signature.

## Boundaries

The local command and the reviewed `main` checkout are trusted. Run them on a trusted machine. Build and tests run inside a network-isolated sandbox with an empty home and read-only access to the required game libraries. The signing process runs separately with the system OpenSSL executable, the key and the approved message. It receives no checkout, game files or GitHub token.

A new branch `rc/X.Y.Z` contains one release commit based on the chosen main revision. It records the source commit, previous release, hashes and exact unprivileged build inputs. Readers may download the unsigned candidate files. Only the signed update goes into the draft until the publisher verifies it. [Users with push access can see drafts](https://docs.github.com/en/rest/releases/releases). The workflow receives only the candidate SHA, draft ID and update digest. It uses the workflow on `main`, checks candidate changes against a fixed file list and derives release metadata from the original reviewed source.

The signed package covers the version, DLL, PDB and manifest. The installer is not Authenticode-signed. The release also contains `SHA256SUMS.txt` for the ZIP, installer and update. A GitHub release can be removed without recalling signed updates that players already have.

## Recovery

| Situation | Action |
|---|---|
| Failure or timeout before dispatch | Run `./release publish` again. It finds the same reserved commit before calculating a new version. If the signed package is cached under the Git directory, it rechecks and reuses it. Otherwise it requires a byte-identical rebuild. |
| A draft or tag already exists | The target commit must match. Rerun the failed Release job or repeat the command for the pending candidate. Only missing files and empty interrupted uploads are retried. Existing mismatched assets block publication. |
| Timeout while publishing | Check the release and rerun the same job. The job verifies a completed release and leaves it unchanged. |
| Running the command again after success | If no release-worthy changes have merged since the last tag, the command reports this and exits successfully without reserving another number. |
| New changes merged during publication | The next release starts from the published tag. Later merges stay on main for that next version. |
| A candidate must be withdrawn | Stop the running workflow, confirm the release is still unpublished and run `./release abandon X.Y.Z`. This records a permanent reservation for the discarded number. A tagged candidate requires manual review. Existing drafts remain for inspection. |
| A published version is broken | Release a higher fixed version. Players can pin an earlier version or restore locally. Never move a tag or sign different files with an issued number. |

Do not share the local cache or log the draft download URL. A failed build or a conflict is a reason to inspect the exact commit, key identity, game and SDK versions before proceeding.
