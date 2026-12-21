# Code Signing Policy

**Status:** Application to the SignPath Foundation open-source program is currently pending. Until approval and integration are complete, Windows release binaries are unsigned.

Once approved and enabled, Windows release builds of **Just a PDF Reader** will use:

> Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

## Team Roles

- **Committers and reviewers:** [@fungsworkshop](https://github.com/fungsworkshop)
- **Approvers:** [@fungsworkshop](https://github.com/fungsworkshop)

## Build & Release Process

- Release executables are built directly from tagged commits in this public repository by GitHub Actions CI ([`.github/workflows/release.yml`](.github/workflows/release.yml)) — never signed from a local developer machine.
- Every release publishes a `SHA256SUMS.txt` checksum alongside the binary on [GitHub Releases](https://github.com/fungsworkshop/just-a-pdf-reader/releases).

## Privacy Policy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it. All PDF files are opened, rendered, searched, and printed locally on your machine.
