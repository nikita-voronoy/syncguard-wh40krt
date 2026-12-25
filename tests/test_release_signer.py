"""Exercise the isolated runner's actual signing step with a throwaway in-memory key."""
import base64
import hashlib
from pathlib import Path
import subprocess
import sys
import tempfile
import textwrap
import unittest


WORKFLOW = (Path(__file__).resolve().parents[1] / ".github/workflows/release.yml").read_text()
SIGN_JOB = WORKFLOW.split("\n  sign:\n", 1)[1].split("\n  publish:\n", 1)[0]
SIGN_SCRIPT = textwrap.dedent(SIGN_JOB.split("      - id: rsa", 1)[1].split("        run: |\n", 1)[1])
REF_SCRIPT = textwrap.dedent(SIGN_JOB.split("        run: |\n", 1)[1].split("      - id: rsa", 1)[0])
BODY = b"isolated SyncGuard test data"
DIGEST = hashlib.sha256(BODY).hexdigest()


class SignerTest(unittest.TestCase):
    def test_only_signer_has_the_key_and_it_cannot_publish(self):
        self.assertEqual(WORKFLOW.count("secrets.SYNCGUARD_SIGNING_KEY"), 1)
        self.assertIn("secrets.SYNCGUARD_SIGNING_KEY", SIGN_JOB)
        self.assertIn("name: release\n", SIGN_JOB)
        self.assertIn("permissions: {}", SIGN_JOB)
        self.assertIn("needs: verify", SIGN_JOB)
        self.assertNotIn("uses:", SIGN_JOB)
        self.assertNotIn("github.token", SIGN_JOB)
        self.assertNotIn("contents: write", SIGN_JOB)
        self.assertNotIn("SIGNING_KEY", REF_SCRIPT)
        self.assertNotIn("secrets.", WORKFLOW.split("\n  publish:\n", 1)[1])

    @unittest.skipUnless(sys.platform == "linux", "GitHub signer uses a Linux memory file")
    def test_openssl_signature_matches_standard_sha256_signing(self):
        # Generate a disposable key, never read any maintainer key or inherit credentials.
        pem = subprocess.check_output(["/usr/bin/openssl", "genpkey", "-algorithm", "RSA",
                                      "-pkeyopt", "rsa_keygen_bits:3072"], env={}, stderr=subprocess.PIPE)
        expected = subprocess.check_output(
            ["/usr/bin/openssl", "dgst", "-sha256", "-sign", "/dev/stdin", __file__],
            input=pem, env={}, stderr=subprocess.PIPE)
        digest = hashlib.sha256(Path(__file__).read_bytes()).hexdigest()
        result, output = self.sign(digest, pem.decode("ascii"))
        self.assertEqual(result.returncode, 0)
        self.assertEqual(result.stdout, b"")
        self.assertEqual(result.stderr, b"")
        self.assertTrue(output == "signature=" + base64.b64encode(expected).decode("ascii") + "\n")

    @unittest.skipUnless(sys.platform == "linux", "GitHub signer uses a Linux memory file")
    def test_invalid_key_or_unreviewed_digest_emits_no_signature(self):
        marker = "not-a-private-key-12345"
        for digest, key in ((DIGEST, ""), (DIGEST, marker), (DIGEST + "\n", marker), ("", marker)):
            result, output = self.sign(digest, key)
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(output, "")
            self.assertNotIn(marker.encode(), result.stderr + result.stdout)

    def sign(self, digest, key):
        with tempfile.TemporaryDirectory() as tmp:
            output = Path(tmp) / "result"
            env = {"SIGNING_KEY": key, "GITHUB_OUTPUT": str(output), "BODY_SHA256": digest}
            result = subprocess.run([sys.executable, "-IS", "-c", SIGN_SCRIPT],
                                    cwd=tmp, env=env, capture_output=True, timeout=20)
            self.assertTrue(set(Path(tmp).iterdir()) <= {output})
            return result, output.read_text() if output.exists() else ""

    @unittest.skipUnless(sys.platform == "linux", "GitHub runner shell")
    def test_signer_rechecks_retired_or_replaced_refs_after_approval(self):
        sha = "1" * 40
        active = sha + "\trefs/heads/rc/0.8.1"
        with tempfile.TemporaryDirectory() as tmp:
            fake = Path(tmp) / "git"
            fake.write_text('#!/bin/sh\nprintf "%s\\n" "$SIMULATED_REFS"\n')
            fake.chmod(0o700)
            for response in (active, "", active.replace("1" * 40, "a" * 40),
                             active + "\n" + sha + "\trefs/heads/rc/abandoned-0.8.1",
                             active + "\n" + sha + "\trefs/tags/v0.8.1"):
                env = dict(PATH=tmp, CANDIDATE=sha, VERSION="0.8.1", SIMULATED_REFS=response)
                result = subprocess.run(["/bin/bash", "-ec", REF_SCRIPT], cwd=tmp, env=env, capture_output=True)
                self.assertEqual(result.returncode == 0, response == active)
