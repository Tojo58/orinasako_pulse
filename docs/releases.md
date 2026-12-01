# Public releases and code signing

The canonical version is Directory.Build.props. A push of a matching vX.Y.Z tag, an explicit release/vX.Y.Z branch, or a manual publication run from dev publishes a development pre-release tagged `vX.Y.Z-dev.<run number>`; development pre-releases are never marked latest. Do not reuse a version after publication; a signed replacement requires a new version. CI publishes the installer, ZIP, release metadata and SHA256SUMS, with GitHub build attestations. Releases can be downloaded without an account. Unsigned versions are explicitly identified as unsigned.

## Authenticode signing (optional until approved)

The pipeline supports SignPath, including the open-source signing service, without storing a certificate/private key in GitHub. In a protected publication configuration, set repository variables SIGNPATH_ENABLED=true, SIGNPATH_ORGANIZATION_ID, SIGNPATH_PROJECT_SLUG, SIGNPATH_SIGNING_POLICY_SLUG, SIGNPATH_PAYLOAD_CONFIGURATION_SLUG, SIGNPATH_SETUP_CONFIGURATION_SLUG, SIGNPATH_CERT_THUMBPRINT; store the restricted signing API token in the SIGNPATH_API_TOKEN secret. The payload configuration must preserve payload/ and installer/ and sign first-party EXE/DLL files, and the setup configuration must sign the final NSIS EXE. The pipeline verifies Windows trust and the expected certificate before it publishes or installs any returned signed artifact. Configure the approved policy and restrict signing to the release workflow. SignPath must approve the project and configure its artifact rules; the workflow does not represent approval. Never store a key or token in source code.

The installer can also be signed by another approved code-signing provider, but its final bytes must be hashed and attested after signing and before public publication. Existing versions must not be overwritten.

## Consuming a release

Each published Windows setup is built by this repository's CI workflow and attested by GitHub for its source commit. Check the attestation with `gh attestation verify <setup.exe> --repo Tojo58/orinasako_pulse --signer-workflow Tojo58/orinasako_pulse/.github/workflows/ci.yml`.

The SHA-256 values and the metadata JSON published next to a binary come from the same release. They detect corruption, but they do not authenticate the binary on their own; the attestation is the provenance proof.

Each consumer chooses its own verification policy: pin a version and SHA-256, verify the attestation before installing, or accept the latest release of this repository. The metadata JSON is not an RSA-signed update manifest, and consumers may maintain their own update trust roots.

No account or remote service from any application is needed to install Orinasako Pulse.

## Rename and compatibility

Orinasako Pulse is the product identity from 2.0.0. The canonical public repository is `Tojo58/orinasako_pulse`. The local protocol (named pipe `orinasako-pulse.v2`) and the remote protocol (`/api/orinasako-pulse/v2`) move to major version 2; this is a deliberate break. The data directory becomes `%ProgramData%\OrinasakoPulse` and the DPAPI entropy changes, so connections enrolled under the old name are not read again and each server must be re-enrolled. The service becomes `OrinasakoPulse`; the installer still retires the old `StorageAgent` registration after a successful start. Validate the migration on Windows before production.
