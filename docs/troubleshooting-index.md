# Troubleshooting index

Start with the symptom visible to the technician or administrator. The linked runbook section contains likely causes and corrective steps.

| Symptom | Start here |
|---|---|
| Deployment fails with "No available instances to satisfy this request" (`03029`) | [Deploy via Template Spec Wizard](setup-instructions.md#step-2-deploy-via-template-spec-wizard) |
| Device displays a passcode, but Portal coupling returns 404 | [Device displays passcode but coupling fails with 404](operations-runbook.md#symptom-device-displays-passcode-but-coupling-fails-with-404) |
| Portal coupling returns 409 | [Portal shows 409 when coupling](operations-runbook.md#symptom-portal-shows-409-when-coupling) |
| Device shows **Device Blocked** | [Device shows Device Blocked after registration](operations-runbook.md#symptom-device-shows-device-blocked-after-registration) |
| Imaging fails at Prepare disk with stage code `FWM` | [Disk layout and firmware mode](session-lifecycle.md#disk-layout-and-firmware-mode) |
| Imaging stays at Prepare disk with "Waiting for the AC adapter" | The device runs on battery. Connect its AC adapter; imaging continues by itself. [AC power](session-lifecycle.md#ac-power) |
| Client receives HTTP 401 after coupling | [Client receives HTTP 401 after coupling](operations-runbook.md#symptom-client-receives-http-401-after-coupling) |
| Devices get HTTP 429 Too Many Requests at startup | [Devices get HTTP 429 Too Many Requests at startup](operations-runbook.md#symptom-devices-get-http-429-too-many-requests-at-startup) |
| Image download returns HTTP 403 or its link expired | [Image download link returns 403](operations-runbook.md#symptom-image-download-link-returns-403) |
| Progress stops during download or another imaging stage | [Progress reporting stops during imaging](operations-runbook.md#symptom-progress-reporting-stops-during-imaging) |
| Waiting or imaging session remains stale in Portal | [Session remains stale in Portal](operations-runbook.md#symptom-session-remains-stale-in-portal) |
| Operation Selection is disabled with a network or service banner | [Operation Selection is disabled](operations-runbook.md#symptom-operation-selection-is-disabled-with-no-network-connection-or-a-similar-banner) |
| Imaging card says no local disk, or several disks, were found | [Imaging card reports a disk problem](operations-runbook.md#symptom-imaging-card-says-no-local-disk-detected-or-local-disks-detected) |
| Device needs Wi-Fi before registration | [Device has no Ethernet](operations-runbook.md#symptom-device-has-no-ethernet-or-needs-wi-fi-to-reach-the-device-gateway) |
| Device does not join the saved Wi-Fi network, or says the Wi-Fi password was rejected | [Device does not join the managed Wi-Fi network](operations-runbook.md#symptom-device-does-not-join-the-managed-wi-fi-network) |
| Media Builder fails USB preparation with stage code `WFI` | The location's Wi-Fi networks could not be fetched or encrypted. Check the Operator API is reachable and an active boot media certificate exists, then retry. [Rotating a Wi-Fi password](operations-runbook.md#rotating-a-wi-fi-password) |
| Session creation takes longer than five seconds | [Session creation takes more than five seconds](operations-runbook.md#symptom-session-creation-takes-more-than-5-seconds) |
| Bulk assignment times out | [Bulk assignment times out for 20 or more sessions](operations-runbook.md#symptom-bulk-assignment-times-out-for-20-or-more-sessions) |
| **Register with Autopilot** is missing or disabled on the device | [Register with Autopilot is missing or disabled](operations-runbook.md#symptom-register-with-autopilot-is-missing-or-disabled-on-the-device) |
| Autopilot hash capture fails on the device | [Hash capture fails on the device](operations-runbook.md#symptom-hash-capture-fails-on-the-device) |
| Autopilot import fails with "Microsoft Graph denied the request" | [Graph denied the request](operations-runbook.md#symptom-autopilot-import-fails-with-microsoft-graph-denied-the-request) |
| Autopilot import fails with an Intune error such as `ZtdDeviceAssignedToOtherTenant` | [Intune rejected the import](operations-runbook.md#symptom-autopilot-import-fails-with-an-intune-error-such-as-ztddeviceassignedtoothertenant) |
| A template group tag is unavailable when approving | [Template group tag unavailable](operations-runbook.md#symptom-a-template-group-tag-is-unavailable-for-a-device) |
| Imaging fails before Prepare disk with "The setup profile for this device could not be downloaded" | The device could not fetch or verify its pinned setup profile. Check the device's network connection and start imaging again. [What the device does](setup-profiles.md#what-the-device-does) |
| Imaging fails with "This setup profile needs a newer Cloud Imaging Client" | Generate a new boot image with the current Media Builder, update the USB media and start imaging again. |
| A script on the timeline failed with "The script could not be downloaded. Check the device's network connection." | The device lost its connection after the image was applied, when the scripts are downloaded again to the installed Windows. Check the network and image the device again. [What the device does](setup-profiles.md#what-the-device-does) |
| Prepare setup shows **Not run** on a finished deployment | The device's boot image predates setup profiles, so the profile was not applied. Generate a new boot image and update the USB media. [Prepare setup](session-lifecycle.md#prepare-setup) |
| Prepare setup shows warnings, or fails the deployment | Open the timeline card; failed items are listed first with their reason. See the table below and [Failure handling](setup-profiles.md#failure-handling). |
| Install drivers is skipped with "No onboarded model matches this device (baseboard 8D41)." | Onboard the model for the OS image's Windows release, or choose a model for the device on the Devices page before starting imaging. [Drivers](drivers.md#onboarding-a-model) |
| Install drivers is skipped with "The OS image has no Windows release set." | Edit the OS image and set its Windows release. [Drivers](drivers.md#how-a-device-gets-its-drivers) |
| The newest Windows release is missing from the Windows release field, and the OS Images page warns "Newer Windows releases may be missing." | Imaging Core cannot read Microsoft's list of Windows releases. Grant `WindowsUpdates.Read.All` by rerunning `post-install.ps1`, which also restarts Imaging Core so the grant takes effect. After granting it any other way, restart the Imaging Core Function App yourself. Check the tenant has a licence that includes Windows Autopatch. The warning gives the reason. [Setup](setup-instructions.md#step-1-complete-the-microsoft-entra-grants) |
| Install drivers is skipped with "This model is not onboarded for the image's Windows release." or "This model has no driver set yet. Run a sync." | The model has no set for that release or an earlier one. Add the release on the model page, or wait for the first set to be built and check the **Downloads** tab. |
| The deployment timeline's **Details** say "This model has no driver set for Windows 11 26H2 yet, so its Windows 11 25H2 set is used." | Expected while the vendor has not published drivers for the new release. Add the release on the model page once the vendor lists the model for it; devices get the new set after its first build. [Drivers](drivers.md#a-release-the-model-has-no-driver-set-for-yet) |
| Imaging fails at Install drivers with "Critical drivers could not be installed: ..." | A component in a critical category could not be downloaded or installed. Check the device's network connection and the model's driver set, then retry. [Install drivers](session-lifecycle.md#install-drivers) |
| A sync reports "Can't reach catalog at ..." or a driver file fails to download | Imaging Core cannot reach the vendor's hosts. Allow outbound HTTPS to them, then press **Sync now**. [Network access](drivers.md#network-access) |
| Media Builder fails USB preparation with stage code `DRV` | Driver files could not be downloaded, or the chosen driver sets do not fit the drive. Try again, clear some driver sets or use a larger drive. [Driver files on the USB drive](drivers.md#driver-files-on-the-usb-drive) |
| A Specialize script or driver installer did not run or failed | Read `C:\Windows\Logs\CloudImaging\SetupRunner.log` on the device. See the table below. |
| A script dialog shows "This script is 25.3 MB. A script can be at most 24 MB." | Split the script, or move large payloads out of it and download them at run time. [Scripts](setup-profiles.md#scripts) |
| A script or answer file dialog shows "The script was not uploaded." or "The answer file was not uploaded." | The upload did not reach the portal. Check the network connection and press **Retry**; the dialog keeps what you typed. |
| Saving a profile fails with "The text of ... was not uploaded. Open the script and press Done again." | The script's text is missing on the server, for example after the dialog stayed open for more than a day. Open the script and press **Done** again, then save. |
| Save is disabled with "... has no locations left. Choose a location or delete the script." | Every location the script runs at was removed from the profile's targeting or deleted. Choose a location for the script or delete it. [Locations](setup-profiles.md#locations) |
| A device did not run a script it should have | The script runs only at selected locations that do not include the location on the device's USB media. Use the location filter on the scripts card to see what a device from that location runs. |
| Deleting a location fails with "... is the only location of setup profile ..." | Add another location to the profile or delete the profile, then try again. [How a device gets its profile](setup-profiles.md#how-a-device-gets-its-profile) |
| Deleting a location fails with "A setup profile that targets ... is being changed" | Someone is saving the profile that targets the location at the same moment. Wait for their save to finish, then delete the location again. |

When investigating session behavior, record the session ID and current state first. Use [Session lifecycle](session-lifecycle.md) to identify the expected next transition, then correlate the same session ID across Client logs and Application Insights. Log locations and starter queries are listed in the [Operations runbook](operations-runbook.md#4-log-locations).

## Setup profile item failures

The same reasons appear on the deployment timeline (Prepare setup) and in the setup runner log.

| Reason | Cause and fix |
|---|---|
| "This boot image has no PowerShell, so the script cannot run." | The boot image was generated by an older Media Builder. Generate a new boot image with Media Builder and update the USB media. |
| "Stopped after N minutes." | The script ran past its timeout and was stopped with every process it started. Fix the script or raise its timeout (at most 30 minutes). |
| "Exited with code N." | The script returned a non-zero exit code. 3010 and 1641 also fail: scripts must not ask for a restart. |
| "The default user profile was not found in the applied image." | The OS image has no `Users\Default\NTUSER.DAT`, so Default user values cannot be written. Check the OS image. |
| "The OS image is not generalized, so Windows setup will not run the setup runner." | The image was captured without `Sysprep /generalize`. Capture the image after Sysprep /generalize. |
| "File does not match the manifest" (setup runner log) | A staged script or installer changed or went missing between the imaging step and Specialize, so the runner skipped it. Re-image the device. |
| "Not run because restarts could not be blocked on this device." | The device could not start the item without the right to restart, so it was not started: a restart inside imaging or Windows setup would break the deployment. Report it with the device's logs. |
| "Not run because an earlier item failed and this profile fails the deployment." | Fail the deployment stopped the step at the first failure. Fix that item and retry. |

`SetupRunner.log` has one line per item: time (UTC), position, kind, quoted name, result, exit code and duration, separated by two spaces. The first and last lines name the profile and its version, or "No setup profile" for a device with driver installers only:

```text
2026-10-23T10:15:02Z  2/3  Script  "Wired 802.1X for the office LAN"  Succeeded  exit 0  12.4 s
```