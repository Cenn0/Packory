# Controlled GitHub Releases

GitHub Actions → **Controlled Packory release** runs **only by explicit manual dispatch on protected `main`**. The version input is a new `vMAJOR.MINOR.PATCH[-alpha/beta/rc.N]` tag. There is no routine automatic production publication.

- **Candidate** (default) runs the quality checks and builds the framework-dependent Linux x64 distribution and OCI archive once. Both artifacts start and pass health checks locally before upload. The workflow reads back both assets from the private draft `candidate-vX.Y.Z`. The job summary records the draft ID and OCI manifest digest for independent review.
- **Public** downloads the approved draft assets by ID and verifies the signed version 2 evidence for the current `main` SHA, the exact public tag, both archive hashes and the OCI manifest digest. It verifies the release draft's distribution and reads back the GHCR version tag and digest reference against the signed manifest digest. It creates or verifies the exact Git tag before making the GitHub draft public. See all eight required evidence reports in [release gates](release-gates.md).

## Required independent approval configuration

Before a public run, require review on the `release-approval` environment and restrict it to protected `main`. Reviewers verify that active tag rules cover the release version, prevent tag updates and deletes, and permit the release workflow's authorized tag creation. Reviewers also verify that immutable releases are enabled. These repository settings require administrator access. The workflow checks the exact tag and immutable release at readback. [GitHub tag rulesets](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-rulesets/available-rules-for-rulesets), [GitHub immutable releases](https://docs.github.com/en/code-security/concepts/supply-chain-security/immutable-releases)

For a public run, set the following environment variables after the acceptance process.

| Environment variable | Meaning |
| --- | --- |
| `PACKORY_PUBLIC_RELEASE_SHA` | Exact 40-character accepted commit from `main` |
| `PACKORY_RELEASE_CANDIDATE_ID` | Numeric release ID of the approved private candidate draft |
| `PACKORY_RELEASE_REVIEWER_KEY_ID` | Identifier of an independently managed verification key |
| `PACKORY_RELEASE_WRITER_POLICY` | Set to `exclusive` only after review confirms exclusive control of the GitHub release draft and the GHCR version tag during promotion |

Set these **environment secrets** (never commit or print them):

| Secret | Meaning |
| --- | --- |
| `PACKORY_RELEASE_EVIDENCE_ZIP_B64` | Base64 ZIP of private `release-manifest.json`, `release-manifest.sig` and all eight signed report JSON summaries. Filenames must be flat, ordinary files without paths; total compressed size at most 6 MiB and each file at most 2 MiB. GitHub secret size limits may require concise, reviewed summaries; keep full raw operational proof in private custody. |
| `PACKORY_RELEASE_REVIEWER_KEY_B64` | Base64-encoded trusted PEM RSA public key, separately controlled from the release author |

The verifier checks both downloaded archives against the signed record. Reviewers independently establish report provenance and assess the intended deployment. Keep private reports and credentials out of GitHub Release assets.

## Artifacts and policy

The GitHub release contains `packory-VERSION-linux-x64.tar.gz` (requires a compatible .NET 10 runtime) and `SHA256SUMS.txt`. Verify downloads using `sha256sum -c SHA256SUMS.txt`. The release notes identify the approved GHCR digest. Review GHCR package visibility before advertising public pull access.

A run can stop after writing the GHCR or Git tag and before publishing the GitHub release. A rerun verifies and reuses an existing exact Git tag, the approved OCI digest and the verified assets. A different commit or digest blocks publication. If the preceding run already published, the retry verifies the same immutable release and returns success.

Keep the controlled release workflow as the sole writer of the GitHub public
release draft and the Packory GHCR version tag during promotion. Reviewers
verify that users, integrations and competing workflows cannot edit the
public draft or its assets between validation and publication. Leave the
writer-policy variable unset if exclusive control cannot be established.
GitHub checks immutability after publication. Draft verification and
publication are separate operations. Registry readback confirms the
version tag at the time of the check. Deploy by the approved digest reference.

The application and SkillSpector Dockerfiles pin their base images by digest. Dependabot proposes updates in separate PRs. Verify the replacement digest against the upstream registry and run the relevant builds and checks before merging an update.

**Current state:** do not set acceptance variables or secrets until the real-provider PostgreSQL/S3 recovery, restore, security, load, privacy, supply-chain and production gates have actual independently reviewed results. GitHub workflow success is not a production certificate.

GitHub suppresses tag-push workflow runs initiated by a release job using `GITHUB_TOKEN`. [GitHub workflow event behavior](https://docs.github.com/en/actions/writing-workflows/choosing-when-your-workflow-runs/triggering-a-workflow)
