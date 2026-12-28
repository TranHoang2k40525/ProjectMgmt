$ErrorActionPreference = 'Stop'
$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
Push-Location $repoRoot
try {
    $targetRef = 'refs/tags/backup-diff-kanban-scrum-old'
    git rev-parse --verify $targetRef | Out-Null
    Write-Host "Restoring tracked workspace files to backup tag 'backup-diff-kanban-scrum-old' (commit baa9785)..." -ForegroundColor Cyan
    git restore --source=$targetRef --worktree -- ProjectMgmt.Solution ProjectMgmt.Core ProjectMgmt.Contracts ProjectMgmt.Modules.Planning ProjectMgmt.Modules.DeliveryIntelligence ProjectMgmt.Modules.IdentityExperience ProjectMgmt.Tests frontend
    Write-Host "Restore completed. Untracked personal files and git history remain intact; review with 'git status' or commit if desired." -ForegroundColor Green
} finally {
    Pop-Location
}

