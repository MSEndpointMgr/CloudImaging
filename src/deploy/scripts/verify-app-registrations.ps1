<#
.SYNOPSIS
    Verify the three Entra ID app registrations from Phase 1, Step 1 are
    configured correctly before continuing to Phase 2 (deploying the Azure
    resources).

.DESCRIPTION
    Read-only sanity check for the manual app registration steps in
    setup-instructions.md. Confirms each registration exists, has the right
    sign-in audience, redirect URI platform, exposed API scope, and app
    roles, and flags the most common mistakes that produce the AADSTS errors
    called out in the guide (AADSTS9002326, AADSTS500011, AADSTS650057).

    This is optional and makes no changes -- it only reads via Microsoft
    Graph. Some things it can't verify from a script and calls out instead:
    admin consent status (shown as a green checkmark on the API permissions
    page) and the Media Builder -> Operator API delegated permission grant
    (Registration 3, step 7), since checking consent status needs Graph
    permissions beyond simple read access.

.PARAMETER PortalClientId
    Application (client) ID of the Cloud Imaging Portal app registration (Registration 1).

.PARAMETER OperatorApiClientId
    Application (client) ID of the Cloud Imaging Operator API app registration (Registration 2).

.PARAMETER MediaBuilderClientId
    Application (client) ID of the Cloud Imaging Media Builder app registration (Registration 3).

.PARAMETER TenantId
    Tenant (directory) ID or primary domain holding the three registrations, shown as
    'Directory (tenant) ID' on each registration's Overview page. Required: an existing Microsoft
    Graph session or a cached browser sign-in for another tenant otherwise makes every
    registration look missing.

.EXAMPLE
    .\verify-app-registrations.ps1 `
        -PortalClientId       "00000000-0000-0000-0000-000000000000" `
        -OperatorApiClientId  "11111111-1111-1111-1111-111111111111" `
        -MediaBuilderClientId "22222222-2222-2222-2222-222222222222" `
        -TenantId             "contoso.onmicrosoft.com"
#>
#Requires -Modules Microsoft.Graph.Authentication, Microsoft.Graph.Applications
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PortalClientId,

    [Parameter(Mandatory)]
    [string] $OperatorApiClientId,

    [Parameter(Mandatory)]
    [string] $MediaBuilderClientId,

    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string] $TenantId
)

$ErrorActionPreference = 'Stop'

$script:failCount = 0
$script:warnCount = 0

function Test-Check {
    param([string] $Name, [bool] $Condition, [string] $FailureHint)
    if ($Condition) {
        Write-Host "  [OK]   $Name"
    } else {
        Write-Host "  [FAIL] $Name" -ForegroundColor Red
        if ($FailureHint) { Write-Host "         $FailureHint" -ForegroundColor Red }
        $script:failCount++
    }
}

function Write-Note {
    param([string] $Message)
    Write-Host "  [MANUAL CHECK] $Message" -ForegroundColor Yellow
    $script:warnCount++
}

function Get-App {
    param([string] $ClientId, [string] $Label)
    try {
        $app = Get-MgApplication -Filter "appId eq '$ClientId'" | Select-Object -First 1
    } catch {
        Write-Host "  [FAIL] $Label lookup failed for client ID $ClientId" -ForegroundColor Red
        # The top-level message is often just "One or more errors occurred", so walk the chain.
        $ex = $_.Exception
        while ($ex) {
            Write-Host "         $($ex.GetType().Name): $($ex.Message)" -ForegroundColor Red
            $ex = $ex.InnerException
        }
        $script:failCount++
        return $null
    }
    if (-not $app) {
        Write-Host "  [FAIL] $Label app registration not found for client ID $ClientId" -ForegroundColor Red
        Write-Host "         Check the client ID, and that the registration lives in tenant $($ctx.TenantId) (the -TenantId you passed)." -ForegroundColor Red
        $script:failCount++
    }
    return $app
}

# ── Ensure Graph connection (read-only) ───────────────────────────────────────

$authModule = Get-Module -ListAvailable Microsoft.Graph.Authentication | Sort-Object Version -Descending | Select-Object -First 1
$appsModule = Get-Module -ListAvailable Microsoft.Graph.Applications  | Sort-Object Version -Descending | Select-Object -First 1
if (-not $authModule -or -not $appsModule) {
    throw "Microsoft Graph PowerShell modules are missing. Run: Install-Module Microsoft.Graph.Authentication, Microsoft.Graph.Applications -Scope CurrentUser"
}
# Mixing majors makes every Graph call fail with the useless "One or more errors occurred".
if ($authModule.Version.Major -ne $appsModule.Version.Major) {
    throw "Microsoft.Graph.Authentication $($authModule.Version) and Microsoft.Graph.Applications $($appsModule.Version) are different major versions. Run: Update-Module Microsoft.Graph.Authentication, Microsoft.Graph.Applications"
}

# Only an existing session already on the requested tenant (by ID) is reused. Anything else is
# disconnected first, because Connect-MgGraph can otherwise silently reuse a cached sign-in for
# another tenant, and every registration then reads as not found.
$ctx = Get-MgContext
if (-not $ctx -or 'Application.Read.All' -notin $ctx.Scopes -or $ctx.TenantId -ne $TenantId) {
    if ($ctx) {
        Disconnect-MgGraph | Out-Null
    }
    Write-Host "Connecting to Microsoft Graph tenant $TenantId (browser sign-in will open)..."
    Connect-MgGraph -Scopes 'Application.Read.All' -TenantId $TenantId -NoWelcome
    $ctx = Get-MgContext
}

# A domain can't be compared to the context's tenant ID, so this only catches a GUID mismatch.
$tenantGuid = [guid]::Empty
if ([guid]::TryParse($TenantId, [ref] $tenantGuid) -and $ctx.TenantId -ne $tenantGuid.ToString()) {
    throw "Signed in to tenant $($ctx.TenantId), not $TenantId. Run Disconnect-MgGraph, then run this script again and sign in with an account from tenant $TenantId."
}

Write-Host "Connected to tenant $($ctx.TenantId) as $($ctx.Account)."
Write-Host "Scopes: $($ctx.Scopes -join ', ')"

# ── Registration 1: Cloud Imaging Portal ──────────────────────────────────────

Write-Host ""
Write-Host "=== Registration 1: Cloud Imaging Portal ==="
$portalApp = Get-App -ClientId $PortalClientId -Label 'Portal'
if ($portalApp) {
    Test-Check "Single tenant" ($portalApp.SignInAudience -eq 'AzureADMyOrg') `
        "Supported account types should be 'Single tenant' (AzureADMyOrg)."
    Test-Check "Has a Single-page application redirect URI" ([bool] $portalApp.Spa.RedirectUris) `
        "Add a platform -> Single-page application with at least a placeholder redirect URI."
    Test-Check "No Mobile/desktop platform added" (-not $portalApp.PublicClient.RedirectUris) `
        "A Mobile/desktop platform on this registration causes AADSTS9002326. Remove it."
    Test-Check "'Allow public client flows' is No" (-not $portalApp.IsFallbackPublicClient) `
        "Authentication -> Advanced settings -> Allow public client flows must be No (also AADSTS9002326)."
    Test-Check "Application ID URI is set" ([bool] $portalApp.IdentifierUris) `
        "Expose an API -> set the Application ID URI (accept the default api://<clientId>)."
    $portalScope = $portalApp.Api.Oauth2PermissionScopes | Where-Object { $_.Value -eq 'user_impersonation' -and $_.IsEnabled }
    Test-Check "'user_impersonation' scope exposed and enabled" ($null -ne $portalScope) `
        "Expose an API -> Add a scope named 'user_impersonation', state Enabled. Missing this causes AADSTS500011."
    foreach ($role in 'CloudImaging.Administrator', 'CloudImaging.Operator', 'CloudImaging.Technician', 'CloudImaging.Reader') {
        $r = $portalApp.AppRoles | Where-Object { $_.Value -eq $role }
        Test-Check "App role '$role' exists (Users/Groups)" ($r -and $r.AllowedMemberTypes -contains 'User') `
            "App roles -> add '$role', allowed for Users/Groups."
    }
    # Optional: only needed when Autopilot registration is turned on and approvers are not Administrators.
    $approverRole = $portalApp.AppRoles | Where-Object { $_.Value -eq 'CloudImaging.AutopilotApprover' }
    if (-not ($approverRole -and $approverRole.AllowedMemberTypes -contains 'User')) {
        Write-Note "Optional app role 'CloudImaging.AutopilotApprover' (Users/Groups) is not defined. Add it only if non-administrators will approve Autopilot registrations."
    }
}

# ── Registration 2: Cloud Imaging Operator API ────────────────────────────────

Write-Host ""
Write-Host "=== Registration 2: Cloud Imaging Operator API ==="
$operatorScope = $null
$operatorApp = Get-App -ClientId $OperatorApiClientId -Label 'Operator API'
if ($operatorApp) {
    Test-Check "Single tenant" ($operatorApp.SignInAudience -eq 'AzureADMyOrg') `
        "Supported account types should be 'Single tenant' (AzureADMyOrg)."
    Test-Check "Application ID URI is set" ([bool] $operatorApp.IdentifierUris) `
        "Expose an API -> set the Application ID URI (accept the default api://<clientId>)."
    $operatorScope = $operatorApp.Api.Oauth2PermissionScopes | Where-Object { $_.Value -eq 'user_impersonation' -and $_.IsEnabled }
    Test-Check "'user_impersonation' scope exposed and enabled" ($null -ne $operatorScope) `
        "Expose an API -> Add a scope named 'user_impersonation', state Enabled. Missing this causes AADSTS650057."
    $portalAccessRole = $operatorApp.AppRoles | Where-Object { $_.Value -eq 'CloudImaging.PortalAccess' }
    Test-Check "App role 'CloudImaging.PortalAccess' exists (Applications)" ($portalAccessRole -and $portalAccessRole.AllowedMemberTypes -contains 'Application') `
        "App roles -> add 'CloudImaging.PortalAccess', allowed for Applications."
    $mediaBuilderAccessRole = $operatorApp.AppRoles | Where-Object { $_.Value -eq 'CloudImaging.MediaBuilderAccess' }
    Test-Check "App role 'CloudImaging.MediaBuilderAccess' exists (Users/Groups + Applications)" `
        ($mediaBuilderAccessRole -and $mediaBuilderAccessRole.AllowedMemberTypes -contains 'User' -and $mediaBuilderAccessRole.AllowedMemberTypes -contains 'Application') `
        "App roles -> add 'CloudImaging.MediaBuilderAccess', allowed for Both (Users/Groups + Applications). Must include Users/Groups or Media Builder calls return 403."
}

# ── Registration 3: Cloud Imaging Media Builder ───────────────────────────────

Write-Host ""
Write-Host "=== Registration 3: Cloud Imaging Media Builder ==="
$mediaBuilderApp = Get-App -ClientId $MediaBuilderClientId -Label 'Media Builder'
if ($mediaBuilderApp) {
    Test-Check "Single tenant" ($mediaBuilderApp.SignInAudience -eq 'AzureADMyOrg') `
        "Supported account types should be 'Single tenant' (AzureADMyOrg)."
    Test-Check "Has a Mobile/desktop redirect URI of http://localhost" ($mediaBuilderApp.PublicClient.RedirectUris -contains 'http://localhost') `
        "Add a platform -> Mobile and desktop applications -> redirect URI http://localhost."
    foreach ($role in 'CloudImaging.Administrator', 'CloudImaging.Operator', 'CloudImaging.Technician') {
        $r = $mediaBuilderApp.AppRoles | Where-Object { $_.Value -eq $role }
        Test-Check "App role '$role' exists (Users/Groups)" ($r -and $r.AllowedMemberTypes -contains 'User') `
            "App roles -> add '$role', allowed for Users/Groups."
    }
    if ($operatorApp -and $operatorScope) {
        $hasPermission = $mediaBuilderApp.RequiredResourceAccess |
            Where-Object { $_.ResourceAppId -eq $operatorApp.AppId } |
            ForEach-Object { $_.ResourceAccess } |
            Where-Object { $_.Id -eq $operatorScope.Id }
        Test-Check "Requests the Operator API's 'user_impersonation' permission" ($null -ne $hasPermission) `
            "Registration 3, step 7: API permissions -> Add a permission -> APIs my organization uses -> search for $($operatorApp.AppId) -> Delegated permissions -> user_impersonation."
    }
}

# ── Things this script can't verify ────────────────────────────────────────────

Write-Host ""
Write-Host "=== Can't be checked automatically ==="
Write-Note "Admin consent is actually granted for every delegated permission above (each API permissions page should show a green checkmark under Status, not just be listed)."
Write-Note "Registration 3, step 7's 'Grant admin consent for <your tenant>' button was clicked after adding the Operator API permission."

# ── Summary ────────────────────────────────────────────────────────────────────

Write-Host ""
if ($script:failCount -eq 0) {
    Write-Host "=== All automated checks passed ($script:warnCount manual check(s) above still to confirm) ===" -ForegroundColor Green
} else {
    Write-Host "=== $script:failCount check(s) failed -- fix these before continuing to Phase 2 ===" -ForegroundColor Red
    exit 1
}
