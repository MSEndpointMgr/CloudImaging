# Contributing to MSEndpointMgr Cloud Imaging

Thank you for helping improve MSEndpointMgr Cloud Imaging. This project performs privileged,
network-facing, and sometimes destructive operations (disk formatting on
target devices, mutual TLS certificate handling, Entra ID role assignment),
so contributions must be focused, testable, and safe.

## Before you start

- Search existing [issues](https://github.com/MSEndpointMgr/CloudImaging/issues)
  and pull requests before opening a new one.
- Open an issue before starting substantial behavior, architecture, or schema
  changes, so the approach can be agreed on first.
- Never include tenant IDs, client secrets, certificates or private keys,
  device-session tokens, SAS/download links, hardware hashes, device
  identifiers, or unredacted logs in an issue, pull request, or commit.
- All contributions are submitted under the repository's [MIT License](LICENSE).
  Participation is governed by the [Code of Conduct](CODE_OF_CONDUCT.md).
- Found a possible security vulnerability? Follow [SECURITY.md](SECURITY.md)
  instead of opening a public issue.

## Development environment

Requires:

- Windows, Git, PowerShell 7+
- .NET SDK matching [global.json](global.json) (currently 10.0.x)
- Node.js 22.x (portal client and server)
- Windows ADK + the matching Windows PE add-on, only needed to test Media
  Builder boot image generation and USB preparation end to end

Restore and build the .NET solution:

```powershell
dotnet restore CloudImaging.sln
dotnet build CloudImaging.sln --configuration Release
```

Install portal dependencies:

```powershell
cd src/cloud-imaging-portal/server; npm install
cd ../client; npm install
```

Local dev servers and other common workflows are available as VS Code tasks
(`Terminal > Run Task`), including `Dev: Run portal server`, `Dev: Run portal
client`, and `Dev: Simulate device session` (exercises the Device Gateway API
without building the WPF client).

## Solution map

| Project | Role |
|---|---|
| `CloudImaging.Contracts` | Shared DTOs/enums referenced by every other .NET project; a change here rebuilds all of them |
| `CloudImaging.Client` | WPF client that runs on the target device in WinPE |
| `CloudImaging.MediaBuilder` | WPF technician workstation app: boot image generation, USB preparation |
| `CloudImaging.DeviceGatewayApi` | Public Azure Functions app; mTLS-secured, device-facing |
| `CloudImaging.OperatorApi` | Public Azure Functions app; Entra ID + app-role secured, used by Portal and Media Builder |
| `CloudImaging.ImagingCoreApi` | Private, VNet-isolated Azure Functions app; owns session state, SAS tokens, image catalog |
| `cloud-imaging-portal/server` | Express backend for the Portal; calls the Operator API |
| `cloud-imaging-portal/client` | React frontend for the Portal |
| `src/deploy` | Bicep infrastructure-as-code and PowerShell deployment/upgrade scripts |

The portal (`cloud-imaging-portal/`) is fully independent of the .NET code.
Keep it that way: it must build and test without the .NET solution present.

API request/response contracts are documented per component under
`specs/*/contracts/`; update the matching file when a route or payload
changes.

## Make a change

- Create a focused branch; keep unrelated changes out of the pull request.
- Follow the existing patterns in the component you're touching, including
  structured logging, log redaction of secrets (see the "Security" section
  in [README.md](README.md)), and existing error/result conventions.
- Update `docs/` or the affected `specs/*/contracts/*.md` file when
  behavior, configuration, or a request/response contract changes.
- Config schema changes (Bicep parameters, `appsettings.json` shape,
  `docs.yaml`-style files) are compatibility contracts across components;
  bump only what actually changed and update every reader/writer together.
- Every public type and member in a non-test .NET project needs an XML doc
  comment (`GenerateDocumentationFile` is on repo-wide). A missing comment
  is a build error (CS1591), not a warning, so this is caught the moment you
  build the project locally.

## Validate the change

Run whichever of these apply to your change (also available as VS Code
tasks):

```powershell
# .NET solution
dotnet build CloudImaging.sln --configuration Release
dotnet test CloudImaging.sln --configuration Release

# Portal client
cd src/cloud-imaging-portal/client; npm run lint; npm run test:run

# Portal server
cd src/cloud-imaging-portal/server; npm run lint; npm run test:run

# Before a public release only
pwsh -NonInteractive -File src/deploy/scripts/verify-release-secrets.ps1
```

Automated checks run the same build/test/lint steps per component on every
pull request, scoped to what changed. Fix failures caused by your change
rather than suppressing them.

### Dependency advisories

Every release workflow halts before it builds or publishes anything if a
dependency that ships in that release has a known High or Critical advisory.
Run the same gate locally:

```powershell
# Backend and portal (release-iac.yml)
./.github/scripts/Assert-NoVulnerableDependencies.ps1 -MinimumSeverity High `
  -Project 'src/CloudImaging.DeviceGatewayApi/CloudImaging.DeviceGatewayApi.csproj',
           'src/CloudImaging.OperatorApi/CloudImaging.OperatorApi.csproj',
           'src/CloudImaging.ImagingCoreApi/CloudImaging.ImagingCoreApi.csproj' `
  -NpmDirectory 'src/cloud-imaging-portal/server',
                'src/cloud-imaging-portal/client'
```

NuGet packages are pinned centrally in `Directory.Packages.props`. Transitive
pinning is enabled there, so a vulnerable transitive dependency is fixed by
adding a `PackageVersion` entry for it under the security overrides at the end
of that file, not by adding a direct `PackageReference`.

Use disposable VMs, test disks, and a non-production Azure tenant for manual
imaging and deployment testing; imaging workflows format disks and Media
Builder workflows erase USB drives.

## Open a pull request

- Use a clear, plain, user-facing title describing the visible outcome, not a
  Conventional Commit-style prefix (write "Fixed the sign-in loop caused by
  stale v1 tokens", not "fix(portal): sign-in loop, v1/v2 token validation").
  The fix/feature/docs category is already conveyed by the PR's label, so
  repeating it in the text is redundant.
- Apply a `bug`, `enhancement`, or `documentation` label as appropriate.
- Explain the reason for the change, what changed, and how you validated it.
- Link related issues with `Closes #123` where applicable.
- Include screenshots for visible Portal UI changes.
- Call out breaking changes, contract changes, and any known limitations.
- If administrators must act on the change (a new app role, a manual Entra ID
  step, an infrastructure change), add it to the release notes file for the
  next release of that stream (see below).

Maintainers may request changes to keep component boundaries, security
posture, and documentation accurate.

### Versions

Every version comes from the release tag at build time; no version is bumped
in the repository. A Client or Media Builder build that is not made by a
release workflow reports `0.0.0-dev`, and the Client shows `dev` and the
commit in its title bar, for example `Cloud Imaging dev f715787`.

### Release notes

Release bodies are not generated. Each release workflow publishes a committed
file, `.github/release-notes/<stream>/<version>.md`, as the GitHub release
body, so the published text equals the file:

| Stream | Workflow | Tag | Example file |
|---|---|---|---|
| `backend` | `release-iac.yml` | `mse-ci-v1.1.0` | `.github/release-notes/backend/v1.1.0.md` |
| `client` | `release-client.yml` | `mse-ci-client-v1.1.0` | `.github/release-notes/client/v1.1.0.md` |
| `mediabuilder` | `release-mediabuilder.yml` | `mse-ci-mediabuilder-v1.1.0` | `.github/release-notes/mediabuilder/v1.1.0.md` |

- The version is the tag minus its stream prefix, for example `v1.1.0`.
  Prerelease tags such as `v1.1.0-beta.1` need their own file.
- A release run fails before any tag is created and before any build when its
  file is missing or empty. The error names the expected path.
- The file must be on `main` before the release tag task runs, because the tag
  tasks tag `origin/main`.
- Start a new file as a copy of the previous one for the same stream, then
  update the version in the artifact table and replace the notices.
- The `-latest` alias releases keep their one-line body pointing at the
  versioned release.

### Simulating a release

Every release workflow can run as a dry run. It builds, checks and packages
the version exactly as the release would, but creates no tag or release and
moves no alias. The packages are kept as an artifact of the run for 7 days.
The branch it runs on must contain the notes file for that version:

```powershell
gh workflow run release-client.yml --ref <branch> -f tag_name=1.1.0 -f dry_run=true
```
