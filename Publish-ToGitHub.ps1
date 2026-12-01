<#
.SYNOPSIS
    One-click GitHub repository creation, code push, and v1.0.0 Release upload for MyASUS Gemini Benefit Tool.
#>
param(
    [string]$RepoName = "ai-pro-asus",
    [ValidateSet("public", "private")]
    [string]$Visibility = "public",
    [string]$ReleaseTag = "v1.0.0"
)

$ErrorActionPreference = "Stop"
$ProjRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $ProjRoot

# 1. Ensure GitHub CLI (gh) is installed
if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
    $ghCandidates = @(
        "C:\Program Files\GitHub CLI\gh.exe",
        "$env:LOCALAPPDATA\Programs\GitHub CLI\gh.exe"
    )
    foreach ($c in $ghCandidates) {
        if (Test-Path $c) {
            $env:Path += ";" + (Split-Path $c -Parent)
            break
        }
    }
}

if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
    Write-Host "[1/4] 正在通过 winget 安装官方 GitHub CLI (gh)..." -ForegroundColor Cyan
    winget install --id GitHub.cli -e --accept-source-agreements --accept-package-agreements
    $env:Path = [System.Environment]::GetEnvironmentVariable("Path","Machine") + ";" + [System.Environment]::GetEnvironmentVariable("Path","User") + ";C:\Program Files\GitHub CLI"
}

# 2. Check GitHub CLI authentication status
Write-Host "[2/4] 检查 GitHub 登录授权状态..." -ForegroundColor Cyan
gh auth status 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) {
    Write-Host "请在弹出的浏览器或终端提示中完成一次 GitHub 账号授权登录：" -ForegroundColor Yellow
    gh auth login --hostname github.com --git-protocol https --web
    if ($LASTEXITCODE -ne 0) { throw "GitHub 登录未完成。" }
}

# Configure local git author from authenticated GitHub profile if not set
$ghUser = (gh api user --jq ".login").Trim()
if (-not (git config user.name)) {
    git config user.name $ghUser
}
if (-not (git config user.email)) {
    git config user.email "${ghUser}@users.noreply.github.com"
}

# 3. Create remote GitHub repository (if not already linked) and push main branch
Write-Host "[3/4] 正在创建并推送至 GitHub 仓库 ($ghUser/$RepoName)..." -ForegroundColor Cyan
$remotes = git remote
if ($remotes -notcontains "origin") {
    gh repo create $RepoName --$Visibility --source=. --remote=origin --description "Lightweight (~3.65 MB) standalone Windows desktop utility for MyASUS Gemini AI Pro eligibility check & benefit redemption (Zero VM / Zero MSIX repack)" --push
} else {
    $originUrl = git remote get-url origin
    if ($originUrl -notmatch "[:/]$([regex]::Escape($ghUser))/$([regex]::Escape($RepoName))(\.git)?$") {
        throw "Origin does not point to $ghUser/$RepoName. Update the remote before publishing."
    }
    git push -u origin main
}

# 4. Upload clean portable ZIP to GitHub Releases
$zipFile = Join-Path $ProjRoot "dist\GeminiBenefitTool_Portable_x64.zip"
if (Test-Path $zipFile) {
    Write-Host "[4/4] 正在发布 GitHub Release ($ReleaseTag) 并上传便携包 GeminiBenefitTool_Portable_x64.zip..." -ForegroundColor Cyan
    gh release view $ReleaseTag 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) {
        $notes = "### Highlights`n- Standalone ~3.65 MB portable Windows x64 tool (GeminiBenefitTool.exe)`n- Zero VM, zero MSIX re-signing, direct WW gateway routing`n- Anonymous 0.5s Gemini_AI_Pro eligibility check & automatic per-SN model/metadata sync`n- 5-minute Windows DPAPI persistent MemberToken cache & 1s fail-fast HTTP 429 protection"
        gh release create $ReleaseTag $zipFile --title "MyASUS Gemini AI Pro Standalone Tool $ReleaseTag" --notes $notes
    } else {
        gh release upload $ReleaseTag $zipFile --clobber
    }
}

$repoUrl = (gh repo view --json url --jq ".url").Trim()
Write-Host "`n========================================================" -ForegroundColor Green
Write-Host "已成功上架 GitHub 开源仓库: $repoUrl" -ForegroundColor Green
Write-Host "========================================================" -ForegroundColor Green
