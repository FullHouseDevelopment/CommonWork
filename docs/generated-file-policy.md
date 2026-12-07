 Tech-debt prevention: generated files
=====================================

Use the reusable action in a checkout-based CI job, pinned to a reviewed CommonWork commit. It inspects Git-tracked paths only; ignored local files are not violations. It does not delete files or rewrite history.

```yaml
- uses: FullHouseDevelopment/CommonWork/.github/actions/generated-file-policy@<reviewed-commit-sha>
  with:
    additional-paths: |
      client/dev-bundle.js
    allowed-paths: |
      fixtures/obj/intentional-fixture.txt
```

The default patterns intentionally cover common build/cache paths rather than all generated assets. Declare project-specific output paths explicitly. Preserve dependency lockfiles and intentional fixtures. Use exact-path exceptions only for intentionally versioned content, with rationale in the consuming repository. Adopt after auditing each repository; do not activate an organization-wide blocking gate without checking false positives.
