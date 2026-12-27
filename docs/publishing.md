# Publishing SyncGuard

The maintainer builds both editions against the installed game on Linux. GitHub signs and publishes the update after the owner reviews the exact build. The [Vortex package](#nexus-mods-and-vortex) has its own approval.

## Regular release

1. Merge reviewed PRs and update a clean local checkout of `main`. Multiple changes can ship together. Use `./release check` on any clean branch for an offline compile and tests without reserving a version.
2. Run `./release publish`. This builds from tracked source, tests the DLL, compares the manifest, translations and PDB source hashes, then creates one public, immutable `rc/X.Y.Z` branch. Its files are unsigned. The command needs Git push access. It uses the public API for reads and never reads a signing key. Once the push succeeds the machine can go offline.
3. In [Actions](https://github.com/nikita-voronoy/syncguard-wh40krt/actions), wait for the candidate's CI and open the **Release** run. Review the source, reserved commit, notes, version and file hashes under **Review candidate**. Compare them with local output. Only approve the **release** deployment for the expected run from `main`. Reject unexpected requests.
4. After approval, GitHub signs the verified update. A separate job checks the result with the client's public key before creating a draft. It builds and verifies the ZIP and EXE, uploads all four assets including `SyncGuard.update` and `SHA256SUMS.txt`, reads them back, publishes the draft and verifies the tag and files again.

**Approval authorizes installation of these exact bytes, including lobby transfers.** The detached signature is passed to the publishing job as public data and may appear in Actions logs before the release is visible. Removing a draft or tag cannot recall signed copies.

## Nexus Mods and Vortex

The [Rogue Trader extension](https://github.com/ChemGuy1611/ChemBoy1-Vortex-Games/blob/40bd2367874989f66fa353a91ba4239f06a94b58/game-warhammer40kroguetrader/index.js#L795-L852) recognises a UMM plugin by its DLL. The ZIP contains only `SyncGuard/SyncGuard.dll`, `SyncGuard/SyncGuard.pdb` and `SyncGuard/Info.json`. Vortex deploys them together under `UnityModManager/SyncGuard`. The DLL embeds the MIT license. Do not use a FOMOD wrapper or bundle the GitHub installer.

For a local test with the game libraries and .NET 10, run these commands from the repository root.

```bash
dotnet build src/SyncGuard -c Release -p:NexusEdition=true
python3 -I tools/nexus.py pack
```

In Vortex, select **Install From File** and choose `dist/SyncGuard-X.Y.Z-Vortex.zip`. Check the deployed folder and **Ctrl+F10 → SyncGuard (Nexus)**. The local package uses the checkout version. Use the verified Actions artifact for a release.

### Initial setup

1. Create the first **Main** file in the Nexus draft with the verified Vortex ZIP. Allow mod manager downloads and mark the file as primary. Publishing the page is a separate manual decision. Under **Manage Files → … → Advanced**, copy the [file ID for automated uploads](https://github.com/Nexus-Mods/upload-action#how-to-find-the-file-id--mod-id). The page ID and file version ID cannot replace it.
2. In the GitHub repository, create an environment named **nexus**. Restrict deployments to the branch `main`, require the repository owner as the only reviewer, allow self-review and disable administrator bypass. Store the [Nexus API key](https://www.nexusmods.com/settings/api-keys) only as the environment secret `NEXUSMODS_API_KEY`. Keep the release signing key in **release**.
3. To enable upload requests, set the **repository variable** `NEXUSMODS_FILE_ID` to the main file ID. Leaving it empty keeps automatic runs in package-only mode.

### Each release

`./release check` verifies both builds offline. The release candidate records `nexus_sha256` separately from the signed GitHub payload. After **Release** publishes, [Nexus Mods](../.github/workflows/nexus.yml) checks the latest tag, reserved commit, source and file hashes. It saves a ready-to-install ZIP as an Actions artifact. The four GitHub Release assets stay unchanged.

Review the destination file ID, version, commit and ZIP SHA-256. **Approving nexus publishes that file version** via the official upload action and updates the mod version. The job verifies the destination, protected environment and ZIP digest again after approval. It enables **Mod Manager Download** and makes this the primary file. It does not edit the description of the mod page.

For recovery, check **Manage Files** first. The upload API creates a version on each request. If the version is absent, start a new **Nexus Mods** run on `main` with the latest version number and select **Request owner approval**. A manual run defaults to package only. Re-running an upload attempt is blocked. Older releases without a Nexus payload require a separate initial package.

## Test the signer without publishing

1. In [Actions → Release](https://github.com/nikita-voronoy/syncguard-wh40krt/actions/workflows/release.yml), run the workflow on `main` with exactly `test` in the candidate field. Only the owner can request this check.
2. Check the run title **Draft-only signing test of published v0.8.0** and the review summary. The update SHA-256 must be `91a5fbcaf9f5e79838f5ce2db180b5acedd4224db98657c3b04c468ded324f29`. Approve the protected `release` deployment only for that run.
3. The same isolated signer rechecks the pinned commit and message digest. The result must reproduce the already public signature byte for byte. The packaging job verifies the update with the client key, builds both installers and checks all four files after uploading them to a new temporary draft. The summary records the hashes and confirms cleanup.

The test creates no reservation or tag and never publishes. It does not exercise the automatic candidate trigger or final publication. If a runner is terminated during upload, inspect only the draft named `Temporary signing test syncguard-test-<run id>-<attempt>` and its run link. Remove it if it is still the untouched test draft. Never publish it.

## One-time setup

- Use Git, Python 3.10+, .NET SDK 10, OpenSSL and Bubblewrap on Linux with user namespaces. Install Rogue Trader and set `RT_GAME_DIR` if needed. Use the original repository as `origin`. Ordinary builds do not need the release key.
- Protect `main` with PRs and the two required CI checks. Limit creation of `rc/*` to the owner as repository administrator. Use a separate rule without bypass to block updates, force pushes and deletions. These rules also protect retirement markers. Block updates, force pushes and deletions of `v*` tags while allowing creation by the publisher.
- Under **Settings → Environments → release**, allow only the branch `main`. Require the repository owner as the sole reviewer. Allow self-review for a solo maintainer and disable administrator bypass. The release checks these settings and fails closed if the environment is missing or less restrictive.
- Keep an encrypted offline backup of the existing RSA-3072 private key. Provision it **only** as the environment secret `SYNCGUARD_SIGNING_KEY`, in its original PEM format. Do not duplicate it as a repository or organization secret. Replacing it with a new key breaks compatibility with existing players.
- A one-time CLI upload from a trusted host uses standard input. Authenticate as the owner, verify the target environment and public key, then run the following command only when provisioning is intended. Never paste the key into workflow inputs, command arguments, PRs or logs.

```bash
gh secret set SYNCGUARD_SIGNING_KEY --repo nikita-voronoy/syncguard-wh40krt --env release < /secure/path/to/update-signing.pem
```

## Trust boundaries

The local compiler and tests run with no network, a fresh home and read-only game libraries. The publisher never falls back to the tracked development DLL. Main and the working index stay unchanged. The immutable candidate contains a single release commit whose parent is a reviewed main revision.

The [release workflow](../.github/workflows/release.yml) runs on `main` after an owner push to a numbered candidate passes CI. A manual retry on `main` requires the same successful CI for the same SHA. Verification and publication use the trusted workflow revision. They reconstruct release metadata, allow only the release file list and inspect candidate binaries as data. They never download the triggering workflow's artifacts.

The signing job runs on a fresh GitHub-hosted Linux machine with no checkout, caches, third-party actions or repository token permissions. It rechecks the reservation after approval. Only the signing step receives the PEM. System OpenSSL signs the SHA-256 digest of the client's exact SGUP1 payload. The private key is held in memory. The publisher has Contents write access and receives only the public signature. The signature covers the version, DLL, PDB and manifest. The Windows installer does not have an Authenticode signature.

Anyone who can change a trusted workflow could change how it handles an approved secret. Review workflow changes carefully. Environment protection controls access to the job, and cannot prevent an approved job from copying the PEM. [GitHub security guidance](https://docs.github.com/en/actions/reference/security/secure-use).

## Recovery

| Situation | Action |
|---|---|
| Build or tests failed before the push | Fix the cause and run `./release publish` again. No version was reserved. |
| Uncertain push result or an existing candidate | Repeat the command to find its SHA. It reuses the existing branch. The same version cannot be pushed twice. |
| Candidate CI failed | Inspect the failure. Rerun CI on the reserved commit for a transient failure. Never edit the reserved branch. |
| Approval was rejected or the Release run did not start | After investigating, use **Actions → Release → Run workflow** on `main` with the full candidate SHA. It must still be the only eligible reservation. Approval is required again for a new signing job. |
| Failure during upload | Use **Re-run failed jobs**. Matching files in the draft are reused. Only missing assets or empty interrupted uploads are retried. A conflict blocks publication. |
| Timeout after publishing | Check the release and rerun the job to reconcile it. A completed release is verified without moving the tag or signing again. |
| A candidate must be withdrawn | Cancel running or pending approval jobs first. Confirm it is untagged and run `./release abandon X.Y.Z`. The permanent marker prevents reuse. Existing drafts remain for inspection. |
| A broken version shipped | Release a higher fixed version. Players can pin or restore an earlier version. Never issue different bytes under the same version. |

New changes merged while a candidate is pending remain available for the following release. Keep game libraries, keys, user saves and credentials out of Git.
