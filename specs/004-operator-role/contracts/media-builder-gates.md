# Contract: Media Builder Gates

**Feature**: [../spec.md](../spec.md) | **Model**: [../data-model.md](../data-model.md) (section 5)

Roles come from the Media Builder registration's ID token, expanded by `MediaBuilderRoles.Expand`.
Every Operator API call still needs `CloudImaging.MediaBuilderAccess` on the Operator API
registration; that requirement is unchanged and independent of the gates below (FR-030).

**Legend**: Adm, Ops, Tech as in the Portal contracts; "None" = signed in with no Media Builder role.

---

## Gates

| # | Gate | Code | Allowed before | Allowed after |
|---|---|---|---|---|
| 1 | Generate Boot Image role gate (Home task row and nav item, hidden without the role) | `ShellViewModel.CanGenerateBootImage`, `OperationSelectionViewModel.CanGenerateBootImage`; openable via `IsGenerateBootImageAvailable` | Adm | Adm, Ops |
| 2 | Boot media certificate check runs at shell start | `ShellViewModel` constructor | Adm | Adm, Ops |
| 3 | Pre-production boot images listed in Prepare USB Storage Device | `PrepareStorageDeviceViewModel.VisibleBootImages` | Adm | Adm, Ops |
| 4 | Prepare USB Storage Device shown | `HasMediaBuilderRole` | Adm, Tech | Adm, Ops, Tech |
| 5 | No-role state (both workflows hidden; Home explains how to get a role) | `HasNoRole` | not Adm and not Tech | not Adm, not Ops and not Tech |

The ADK gate and the certificate status gate (Not configured, Access denied, Check failed) dim
Generate Boot Image for a role that can use it, with the reason in place of its description:
ADK first, then the certificate status. Home's Status section carries the fix. A role that can't
use a workflow doesn't see it, so there is no role reason any more.

Gate 2 matters: `_certificateStatus` starts as `Configured`, and the check is skipped for any user
it is not triggered for. Opening gate 1 without gate 2 would offer generation to an Operator user
with no certificate configured (US3 AS3).

## Outcome per user

| User | Generate Boot Image | Prepare USB | Pre-production images |
|---|---|---|---|
| Adm, ADK, certificate configured | Available | Available | Listed |
| Ops, ADK, certificate configured | Available | Available | Listed |
| Ops, no ADK | Dimmed: `Needs the Windows ADK` | Available | Listed |
| Ops, certificate missing, refused or unverifiable | Dimmed with the certificate reason | Available | Listed |
| Tech | Hidden | Available | Not listed |
| None | Hidden; Home names Technician, Operator or Administrator | Hidden | n/a |
| Ops on Media Builder, no Ops or Adm on Portal | Generates locally; Portal upload refused with 403 | Available | Listed |

## View model API changes

| Member | Before | After |
|---|---|---|
| `EntraAuthenticationService.HasMediaBuilderRole` | `IsAdministrator \|\| IsTechnician` | expanded set contains Technician |
| `EntraAuthenticationService.CanGenerateBootImage` | n/a | **new**: expanded set contains Operator |
| `EntraAuthenticationService.CanSeePreProductionBootImages` | n/a | **new**: expanded set contains Operator |
| `OperationSelectionViewModel(..., bool isAdministrator, ...)` | parameter `isAdministrator` | parameter `canGenerateBootImage` |
| `PrepareStorageDeviceViewModel.VisibleBootImages(images, bool isAdministrator)` | parameter `isAdministrator` | parameter `canSeePreProduction` |
| `ShellViewModel.IsAdministrator` | gate input | replaced by `CanGenerateBootImage` |

## User-facing strings

| Location | Before | After |
|---|---|---|
| `OperationSelectionViewModel.GenerateBootImageUnavailableReason` (no role) | `Requires the Technician or Administrator role.` | `Requires the Technician, Operator or Administrator role.` |
| `OperationSelectionViewModel.GenerateBootImageUnavailableReason` (role) | `Requires the Administrator role.` | `Requires the Operator or Administrator role.` |
| `OperationSelectionViewModel.PrepareUsbUnavailableReason` | `Requires the Technician or Administrator role.` | `Requires the Technician, Operator or Administrator role.` |
| `ShellViewModel.GenerateBootImageUnavailableReason` (no role) | `Generate Boot Image requires the Technician or Administrator role.` | `Generate Boot Image requires the Technician, Operator or Administrator role.` |
| `ShellViewModel.GenerateBootImageUnavailableReason` (role) | `Generate Boot Image requires the Administrator role.` | `Generate Boot Image requires the Operator or Administrator role.` |
| `ShellViewModel.PrepareUsbUnavailableReason` | `Prepare USB Device requires the Technician or Administrator role.` | `Prepare USB Device requires the Technician, Operator or Administrator role.` |
| `OperationSelectionView.xaml` Generate tile caption (role) | `Requires the Administrator role` | `Requires the Operator or Administrator role` |
| `OperationSelectionView.xaml` Generate tile caption (no role) | `Requires the Technician or Administrator role` | `Requires the Technician, Operator or Administrator role` |
| `OperationSelectionView.xaml` Prepare tile caption (no role) | `Requires the Technician or Administrator role` | `Requires the Technician, Operator or Administrator role` |
| `OperationSelectionView.xaml` no-role banner | `... assign you the Technician role to prepare USB media, or the Administrator role to also generate boot images.` | `... assign you the Technician role to prepare USB media, or the Operator role to also generate boot images.` |
| `OperationSelectionView.xaml` role banner | `Administrator role required.` / `Generating boot images is restricted to the Administrator role. Ask your Cloud Imaging administrator to grant it if you need access.` | `Operator role required.` / `Generating boot images requires the Operator or Administrator role. Ask your Cloud Imaging administrator to assign it.` |
| `OperationSelectionView.xaml` Operator API denied banner | `... granted separately from your Technician or Administrator role ...` | `... granted separately from your Technician, Operator or Administrator role ...` |
| `OperatorApiErrorDescription.AccessDenied` | same phrase as above | same change |
| `PrepareStorageDeviceViewModel` empty-list status | `No production boot images are available yet. An Administrator must promote one in the portal.` | `No production boot images are available yet. An Operator or Administrator user must promote one in the portal.` |
| `PrepareStorageDeviceViewModel` boot image list label | `v{Version} \u00B7 {Architecture} \u00B7 Wi-Fi ({Size}){Stage}` (middle dots) | `v{Version}, {Architecture}, Wi-Fi ({Size}){Stage}` |

15 occurrences. All ASCII punctuation, no requirement or task identifiers (FR-039, FR-040). The
middle dot is written as its escape here so this contract stays free of the character. No Media
Builder test asserts on the boot image label (searched `tests/CloudImaging.MediaBuilder.Tests`).

Since superseded on Home and in the navigation: what the role can't use is hidden, so the role
reasons, tile captions and banners above are gone. Generate Boot Image's dimmed reasons are
`Needs the Windows ADK`, `Needs a boot media certificate`, `Needs access to the Cloud Imaging
Operator API` and `The boot media certificate could not be checked`; the no-role card says
`Ask your Cloud Imaging administrator for the Technician role to prepare USB devices, or the
Operator role to also generate boot images.`
