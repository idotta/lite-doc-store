# GitHub Actions CI/CD Documentation

This repository uses GitHub Actions for Continuous Integration and Continuous Deployment. Below is a description of each workflow and how to use them.

## Workflows

### 1. CI Workflow (`ci.yml`)

**Triggers:**
- Push to `main` or `develop` branches
- Pull requests to `main` or `develop` branches
- Manual dispatch

**Jobs** (`ubuntu-latest`, except **Build and Test**, which runs on all three OSes):
- **Build and Test**: Builds, runs unit + integration tests with coverage, runs every example (`-- all`), renders a ReportGenerator summary into the job summary from that same test run, and fails the job if coverage drops below the floors in the workflow `env:` block. Matrixed over `ubuntu-latest`, `windows-latest` and `macos-latest` with `fail-fast: false`; the coverage report and gate run on Linux only (the same tests cover the same code everywhere, and the gate is a Bash script), and each runner uploads its own `test-results-<os>` artifact
- **Pack**: Packs the library, asserts the nupkg/snupkg actually contain the README, icon, XML docs and PDB, and fails if an `InternalsVisibleTo` friend name (the test or benchmark assemblies) leaked into the shipped DLL
- **AOT Publish**: Publishes `examples/AotVerification` for `linux-x64` with trim/AOT warnings as errors, then runs the native binary
- **Dependency Audit**: Fails on vulnerable packages (`dotnet list package --vulnerable --include-transitive`); reports deprecated ones
- **Security Scan**: CodeQL analysis (`security-extended`)

**Purpose:**
Core CI: the code builds, tests pass, the samples still run against the current API, the package is well formed, the AOT claim is proven by an actual Native AOT publish + run, and no vulnerable dependency slips in.

**Why the matrix is on the test job only:** what differs per OS is file locking, path handling and WAL sidecar deletion — the integration tests carry Windows-specific file-lock workarounds that a Linux-only pipeline never exercised. The bundled SQLite does *not* differ: the native `e_sqlite3` ships with the pinned `SQLite` package (sqlite.org), so every runner gets the same version. Packing, AOT publishing, the dependency audit and CodeQL would re-prove the same thing on each runner, so they stay single-OS.

**Artifacts:**
- Test results (TRX) and the coverage HTML report
- NuGet package (validation only, versioned `0.0.0-ci`)

**Note:** Formatting, static analysis and documentation checks live in the separate Code Quality workflow.

### 2. Publish Workflow (`publish.yml`)

**Triggers:**
- When a release is published on GitHub
- Manually (`workflow_dispatch`) with a `tag` input, to re-publish an existing release tag using the workflow on the dispatched branch — e.g. when the tag's own copy of `publish.yml` cannot publish. The tag's source is checked out, built and pushed

**Steps (single `deploy` job):**
- Resolves `VERSION` from the release tag (`refs/tags/vX.Y.Z`, or the `tag` input on dispatch) **before** building, and passes `-p:Version=` to build and pack, so the assembly version and the package version always match
- Validates the resolved version against SemVer and fails the job otherwise. Git allows shell metacharacters (`;`, backticks) in a tag name, so the value is also read as `"$VERSION"` from the step environment rather than expanded into the `run` script by `${{ }}` — template expansion happens before Bash parses the line, which would let anyone who can publish a release inject a command ahead of attestation and push. Same reason the tag ref and `NUGET_API_KEY` are passed via `env:`
- Builds, tests, packs (symbols included as `.snupkg` via the csproj)
- Attests build provenance for the packed nupkg
- Logs in to nuget.org with trusted publishing (`NuGet/login` v1.2.0, pinned by commit SHA): the job's GitHub OIDC token (`id-token: write`) is exchanged for an API key valid for one hour; no long-lived key is stored
- Pushes `*.nupkg` and `*.snupkg` separately with that key, both with `--skip-duplicate`

**Required setup:**
- A trusted publishing policy on nuget.org (username → Trusted Publishing): repository owner `idotta`, repository `lite-doc-store`, workflow file `publish.yml`, no environment, scope "push new versions" with glob `LiteDocumentStore`
- The workflow passes `user: idotta`, the nuget.org profile that owns the policy (the package owner, public on nuget.org); change it there if ownership moves

**How to Publish:**
- Create a release on GitHub with a tag like `v1.0.0`; the workflow publishes to NuGet.org

### 3. Code Quality Workflow (`code-quality.yml`)

**Triggers:**
- Push to `main` or `develop` branches
- Pull requests to `main` or `develop` branches
- Weekly on Sunday at midnight
- Manual dispatch

**Jobs:**
- **Format Check**: Validates code formatting with `dotnet format`
- **Static Code Analysis**: Runs .NET analyzers with warnings as errors

(Coverage reporting lives in the CI workflow, not here. So does the CodeQL security scan; XML documentation is enforced by the analyzer build, since `GenerateDocumentationFile` turns a missing doc comment into a warning and the build treats warnings as errors.)

**Purpose:**
Formatting and static analysis. Runs in parallel with CI to provide feedback without blocking the main pipeline.

### 4. Stale Issues/PRs Workflow (`stale.yml`)

**Triggers:**
- Daily at midnight
- Manual dispatch

**Configuration:**
- Issues: Marked stale after 60 days, closed after 7 more days. Exempt labels: `pinned`, `security`, `bug`
- PRs: Marked stale after 30 days, closed after 7 more days. Exempt labels: `pinned`, `security` — `bug` exempts issues only

## Dependabot

Dependabot is configured to automatically check for updates:
- NuGet packages: Weekly on Monday
- GitHub Actions: Weekly on Monday

## Setup Instructions

### 1. NuGet trusted publishing

Publishing uses no API key secret. Instead:

- On nuget.org, click your username → **Trusted Publishing** and add a policy: repository owner
  `idotta`, repository `lite-doc-store`, workflow file `publish.yml` (file name only), environment
  empty. Scope: push new versions only, glob pattern `LiteDocumentStore` (the exact package ID — a
  wider glob would let this workflow push any package the owner holds).

See https://learn.microsoft.com/nuget/nuget-org/trusted-publishing.

### 2. Repository Settings

Enable these settings in your repository:

1. **Actions → General:**
   - Allow all actions and reusable workflows

2. **Code security and analysis:**
   - Enable Dependabot alerts
   - Enable Dependabot security updates

3. **Branches:**
   - Protect `main` branch
   - Require status checks to pass before merging
   - Require branches to be up to date before merging

### 3. Release Process

1. Create a new release on GitHub:
   - Tag: `v1.0.0` (follow semantic versioning) — the workflow reads the version from this tag and
     passes it to build and pack, so there is no version to update in code
   - Title: `Release 1.0.0`
   - Description: Changelog
2. Publish the release
3. GitHub Actions will automatically:
   - Run all tests
   - Create the NuGet package and symbols
   - Attest build provenance
   - Publish both to NuGet.org

The workflow does not attach the package to the GitHub release; the release page carries the source
archives only.

## Status Badges

Add these badges to your README:

```markdown
[![CI](https://github.com/idotta/lite-doc-store/actions/workflows/ci.yml/badge.svg)](https://github.com/idotta/lite-doc-store/actions/workflows/ci.yml)
[![Code Quality](https://github.com/idotta/lite-doc-store/actions/workflows/code-quality.yml/badge.svg)](https://github.com/idotta/lite-doc-store/actions/workflows/code-quality.yml)
[![NuGet](https://img.shields.io/nuget/v/LiteDocumentStore.svg)](https://www.nuget.org/packages/LiteDocumentStore/)
```

There is no coverage badge: coverage is measured by ReportGenerator and gated inside the CI
workflow, never uploaded to a coverage service, so a Codecov badge would render "unknown".

## Troubleshooting

### Build Failures

1. Check the workflow logs for detailed error messages
2. Ensure all dependencies are compatible with .NET 10
3. Verify SQLite 3.54.1+ is loaded — the native library comes from the `SQLite` package pinned in
   `Directory.Packages.props` (above the 3.53.4 `SQLitePCLRaw.bundle_e_sqlite3` asks for), and
   `SQLitePCLRaw.lib.e_sqlite3` must not be in the graph (the AOT job fails if the publish folder
   holds more than one `e_sqlite3`)

### Publish Failures

1. Verify the nuget.org trusted publishing policy is active (a policy created for a private repo stays temporary until its first publish) and the workflow's `user:` names its owner
2. Check that the version number doesn't already exist on NuGet.org
3. Ensure the package ID `LiteDocumentStore` is available or owned by you

### Coverage Gate Failures

The `Coverage gate` step fails the build when line, branch or method coverage falls under
`MIN_LINE_COVERAGE` / `MIN_BRANCH_COVERAGE` / `MIN_METHOD_COVERAGE` (93 / 90 / 96), set in the
workflow `env:` block. It prints one line per metric, so the log names which one missed.

1. Download the `test-results-ubuntu-latest` artifact and open `coverage-report/index.html` to
   see what the change left uncovered - the gate reads that same report. Only the Linux runner
   produces it; the Windows and macOS artifacts hold TRX files alone.
2. Reproduce locally with the numbers CI sees. Delete `TestResults/` first: `coverlet.MTP` gives
   every run's cobertura file a unique, timestamped name, so files from earlier runs would be
   merged into the report. Then
   `dotnet test --solution LiteDocumentStore.slnx -c Release --results-directory TestResults --coverlet --coverlet-output-format cobertura`
   (xunit v3 on Microsoft.Testing.Platform; coverage comes from `coverlet.MTP`), then the same
   report command the workflow runs -
   `reportgenerator -reports:'TestResults/coverage.cobertura*.xml' -targetdir:coverage-report -reporttypes:'Html;MarkdownSummaryGithub;TextSummary;JsonSummary'`.
   Keep `Html` in the list or step 1's `index.html` is never produced, and keep the glob anchored
   at `TestResults` so a stale cobertura file elsewhere in the tree cannot skew the numbers
3. The fix is a test, not a lower floor. Raise the floors only when coverage has genuinely
   climbed and you want to hold the new ground.
4. `no coverage summary at coverage-report/Summary.json` means the report step produced
   nothing - look at the test runs above it, not at the gate.

## Contributing

When contributing:
1. Fork the repository
2. Create a feature branch
3. Make your changes
4. Ensure all tests pass locally: `dotnet test`
5. Create a pull request
6. CI will automatically run on your PR
7. Address any issues flagged by CI
