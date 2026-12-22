"""Regression guard for main GHCR image qualification and obsolete CI-run skips.

This inspects the declared workflow, not a substitute for a real GHCR pull.
"""
from pathlib import Path
import unittest

WORKFLOW = (Path(__file__).resolve().parents[1] /
            ".github/workflows/container-publish.yml").read_text(encoding="utf-8")


def step_block(title):
    heading = "      - name: " + title + "\n"
    if WORKFLOW.count(heading) != 1:
        raise AssertionError("Expected exactly one workflow step: " + title)
    return WORKFLOW.split(heading, 1)[1].split("\n      - name: ", 1)[0]


class ImagePublicationContractTests(unittest.TestCase):
    def test_only_successful_main_push_from_this_repository(self):
        for phrase in (
            "github.event.workflow_run.event == 'push'",
            "github.event.workflow_run.conclusion == 'success'",
            "github.event.workflow_run.head_branch == 'main'",
            "github.event.workflow_run.head_repository.full_name == github.repository",
        ):
            self.assertIn(phrase, WORKFLOW)

    def test_superseded_commit_skipped_before_new_build_files_are_read(self):
        section = step_block(
            "Verify CI source and skip superseded commits before using new build files")
        self.assertIn("id: eligibility", section)
        self.assertIn('test "$(git rev-parse HEAD)" = "$SOURCE_SHA"', section)
        self.assertIn('git ls-remote origin refs/heads/main', section)
        self.assertLess(section.index('echo "eligible=false"'),
                        section.index("docker compose -f compose.ghcr.yaml"))
        self.assertIn('echo "eligible=true"', section)
        for title in (
            "Build Packory and offline SkillSpector images",
            "Smoke-test images before publishing",
            "Publish SHA and main tags to GitHub Container Registry",
        ):
            self.assertIn("if: steps.eligibility.outputs.eligible == 'true'",
                          step_block(title))

    def test_exact_revision_and_digest_are_verified_before_moving_main(self):
        section = step_block("Publish SHA and main tags to GitHub Container Registry")
        self.assertIn('docker pull "$image:sha-$SOURCE_SHA"', section)
        self.assertIn('test "$actual_revision" = "$SOURCE_SHA"', section)
        self.assertIn('test "$(registry_manifest_digest "$image:sha-$SOURCE_SHA")" = "$expected_digest"', section)
        self.assertLess(section.index("Registry-authenticated SHA image read-back"),
                        section.index('copy_image "main promotion for ${image##*/}"'))

    def test_prepared_oci_manifest_is_used_for_both_remote_tags(self):
        section = step_block("Publish SHA and main tags to GitHub Container Registry")
        for phrase in (
            'skopeo login --authfile "$auth_file" --tls-verify=true',
            'docker image save --output "$archive" "$image:build"',
            'copy_image "OCI staging for $name" --format oci --dest-compress-format gzip',
            'copy_image "SHA upload for $name" --preserve-digests --dest-tls-verify=true',
            '--dest-authfile "$auth_file" --digestfile "$publish_root/$name.digest"',
            'copy_image "main promotion for ${image##*/}" --preserve-digests --src-tls-verify=true --dest-tls-verify=true',
            '"docker://$image@$expected_digest" "docker://$image:main"',
            'test "$(registry_manifest_digest "$image:main")" = "$expected_digest"',
            'readonly uploaded_digests',
            '--expected-packory-manifest "${uploaded_digests[$PACKORY_IMAGE]}"',
            '--expected-scanner-manifest "${uploaded_digests[$SCANNER_IMAGE]}"',
            'expected_digest="${uploaded_digests[$image]}"',
        ):
            self.assertIn(phrase, section)
        self.assertNotIn("docker push", section)

    def test_github_summary_never_executes_markdown_as_shell_commands(self):
        section = step_block("Publish SHA and main tags to GitHub Container Registry")
        for line in section.splitlines():
            if '>> "$GITHUB_STEP_SUMMARY"' in line:
                with self.subTest(line=line.strip()):
                    # An unescaped Markdown backtick inside a Bash double-quoted
                    # echo is command substitution, not formatting.
                    self.assertNotRegex(line, r"(?<!\\)`")

    def test_superseded_run_does_not_upload_nonexistent_delivery_evidence(self):
        section = step_block("Publish SHA and main tags to GitHub Container Registry")
        evidence = step_block("Preserve exact-revision anonymous delivery evidence")
        self.assertIn("id: publication", section)
        self.assertIn("if: always() && steps.publication.outputs.delivery_verified == 'true'", evidence)
        marker = 'echo "delivery_verified=true" >> "$GITHUB_OUTPUT"'
        self.assertEqual(1, section.count(marker))
        # Early superseded exits produce no proof and therefore no upload attempt.
        # A later tag-promotion failure still preserves a completed byte proof.
        self.assertLess(section.index('exit 0'), section.index(marker))
        self.assertLess(section.index('scripts/verify_container_delivery.py'), section.index(marker))
        self.assertLess(section.index(marker), section.index('copy_image "main promotion for ${image##*/}"'))
        self.assertIn("if-no-files-found: error", evidence)

    def test_full_anonymous_delivery_is_required_before_moving_mutable_tags(self):
        section = step_block("Publish SHA and main tags to GitHub Container Registry")
        self.assertIn('env -u GHCR_TOKEN -u DOCKER_CONFIG python3 scripts/verify_container_delivery.py', section)
        self.assertLess(section.index('scripts/verify_container_delivery.py'),
                        section.index('copy_image "main promotion for ${image##*/}"'))
        self.assertIn("NOT independently approved production releases", section)
        self.assertIn("container-delivery-${{ env.SOURCE_SHA }}", WORKFLOW)

    def test_attestation_inputs_come_from_both_verified_exact_revision_manifests(self):
        publication = step_block("Publish SHA and main tags to GitHub Container Registry")
        verifier = publication.index("scripts/verify_container_delivery.py")
        digest_output = publication.index("printf 'app_digest=%s")
        proof_complete = publication.index('echo "delivery_verified=true"')
        self.assertLess(verifier, digest_output)
        self.assertLess(digest_output, proof_complete)
        for pin in (
            '--expected-packory-manifest "${uploaded_digests[$PACKORY_IMAGE]}"',
            '--expected-scanner-manifest "${uploaded_digests[$SCANNER_IMAGE]}"',
        ):
            self.assertLess(verifier, publication.index(pin))
            self.assertLess(publication.index(pin), digest_output)
        self.assertIn(
            '"${uploaded_digests[$PACKORY_IMAGE]}" "${uploaded_digests[$SCANNER_IMAGE]}" >> "$GITHUB_OUTPUT"',
            publication,
        )
        self.assertIn("readonly uploaded_digests", publication)
        self.assertIn("=~ ^sha256:[0-9a-f]{64}$", publication)

    def test_attestations_use_a_separate_job_with_exact_oidc_source(self):
        publish, attest = WORKFLOW.split("\n  attest:\n", 1)
        self.assertNotIn("id-token: write", publish)
        self.assertNotIn("attestations: write", publish)
        self.assertNotIn("packages: write", attest)
        self.assertNotIn("actions/checkout", attest)
        self.assertIn("needs: publish", attest)
        self.assertIn("needs.publish.outputs.delivery_verified == 'true'", attest)
        self.assertIn("github.sha == github.event.workflow_run.head_sha", attest)
        self.assertIn("github.ref == 'refs/heads/main'", attest)
        self.assertIn("id-token: write", attest)
        self.assertIn("attestations: write", attest)
        self.assertEqual(attest.count("push-to-registry: false"), 2)
        self.assertEqual(attest.count("actions/attest@1e69f48acb82d1966a394da916b4c1698aa569d6"), 2)
        for service, output in (("packory", "app_digest"), ("packory-skillspector", "scanner_digest")):
            self.assertIn("subject-name: ghcr.io/cenn0/" + service + "\n", attest)
            self.assertIn("subject-digest: ${{ needs.publish.outputs." + output + " }}", attest)


if __name__ == "__main__":
    unittest.main()
