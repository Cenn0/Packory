"""Regression tests for the executable container runtime security gate."""
import contextlib
import io
from pathlib import Path
import subprocess
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
import check_container_runtime as gate


def runtime_output(core="10.0.16", aspnet="10.0.16"):
    return (f"Microsoft.NETCore.App {core} [/shared/core]\n"
            f"Microsoft.AspNetCore.App {aspnet} [/shared/aspnet]\n")


class RuntimeSecurityTests(unittest.TestCase):
    def test_fixed_and_newer_stable_patches(self):
        for version in ("10.0.16", "10.0.17", "10.0.100"):
            with self.subTest(version=version):
                self.assertEqual(gate.validate_runtimes(runtime_output(version))[gate.FAMILIES[0]], version)

    def test_vulnerable_or_incompatible_runtime_rejected(self):
        for version in ("10.0.15", "10.0.9", "10.0.16-preview.1", "11.0.1", "10.1.16"):
            with self.subTest(version=version), self.assertRaises(ValueError):
                gate.validate_runtimes(runtime_output(version))
            with self.subTest(aspnet=version), self.assertRaises(ValueError):
                gate.validate_runtimes(runtime_output(aspnet=version))

    def test_missing_duplicate_and_malformed_evidence_rejected(self):
        valid = runtime_output()
        for output in ("", valid.splitlines()[0], valid + valid,
                       valid.replace("[/shared/core]", "invalid")):
            with self.subTest(output=output), self.assertRaises(ValueError):
                gate.validate_runtimes(output)

    def test_immutable_local_image_and_no_network(self):
        image_id = "sha256:" + "a" * 64
        with patch.object(gate, "docker_output", side_effect=[image_id, runtime_output()]) as run:
            self.assertEqual(gate.check_image("packory:ci")[0], image_id)
        self.assertEqual(run.call_args_list[1].args,
                         ("run", "--rm", "--pull=never", "--network=none",
                          "--entrypoint", "dotnet", image_id, "--list-runtimes"))

    def test_invalid_identity_never_runs_image(self):
        with patch.object(gate, "docker_output", return_value="invalid") as run:
            with self.assertRaises(ValueError):
                gate.check_image("packory:ci")
        self.assertEqual(run.call_count, 1)

    def test_failure_is_nonzero_and_diagnostics_are_redacted(self):
        for error in (ValueError("synthetic confidential detail"),
                      subprocess.CalledProcessError(1, ["docker"], stderr="synthetic confidential detail")):
            with patch.object(gate, "check_image", side_effect=error), contextlib.redirect_stderr(io.StringIO()) as log:
                self.assertEqual(gate.main(["packory:ci"]), 1)
                self.assertNotIn("synthetic confidential detail", log.getvalue())

    def test_missing_image_argument_is_nonzero(self):
        with contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(gate.main([]), 1)


if __name__ == "__main__":
    unittest.main()
