# SDKs in a selected service release

A service opts in with .github/release/sdk-packages.json. Supported keys are python and npm. For FullHouse.Auth the exact identities are fullhouse-auth and @fullhousedevelopment/auth. Billing uses billing in both names. Omit an ecosystem until the corresponding SDK has landed. Existing NuGet manifests and service-only releases retain their semantics.

During read-only staging the tool checks out the selected commit in a temporary directory, stamps the resolved tag version and runs the service's package/clean-install checks. Each script copies its verified artifacts into SDK_ARTIFACT_DIR. Staging requires the expected wheel and sdist together, and checks their embedded identities. npm tarballs require the repository's organization scope and restricted GitHub registry configuration.

The protected publisher signs one inventory covering all release assets. Python distributions are private release downloads. An operator can verify the signature and checksums, then upload those exact files to an independently approved private PyPI-compatible index. No public index or upload credential is configured here. For npm the publisher uses a scoped registry credential and requires matching SHA-512 registry integrity before completing the release. Conflicting bytes or unverified registry access stop publication.

VPS promotion continues to transfer only deployment assets. Upgrade the separately provisioned host verifier before promoting a release whose signed inventory includes Python or npm files. No running service deployment is required to consume a published SDK.
