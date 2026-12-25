param([string]$DotNet = 'dotnet', [string]$Python = 'python', [string]$Destination, [switch]$UiOnly)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
Push-Location $root
try {
    if (!$Destination) { $Destination = Join-Path $root 'build/ninja3-net11/candidate' }
    $worker = Join-Path $destination 'worker'
    & $DotNet publish winui/Ninja3Assistant.csproj -c Release -r win-x64 -p:Platform=x64 -p:PublishAot=true -o $destination
    if ($LASTEXITCODE -ne 0) { throw 'WinUI publish failed.' }
    & $DotNet publish assistant_host/Ninja3AssistantHost.csproj -c Release -r win-x64 -o $destination
    if ($LASTEXITCODE -ne 0) { throw 'Tray host publish failed.' }
    if ($UiOnly) { Write-Output $destination; return }
    # The release must compile every policy, including edits made during a diagnostic build.
    & $DotNet build worker/Ninja3Worker.csproj -c Release -r win-x64 --no-incremental
    if ($LASTEXITCODE -ne 0) { throw 'Frame Worker build failed.' }
    & $DotNet publish worker/Ninja3Worker.csproj -c Release -r win-x64 --no-restore -o $worker
    if ($LASTEXITCODE -ne 0) { throw 'Frame Worker publish failed.' }

    $assets = @(
        'warm-snow/home-entry.png', 'warm-snow/hall-title.png', 'warm-snow/hall-card.png', 'warm-snow/landing-title.png',
        'warm-snow/tasks-icon.png', 'warm-snow/tasks-title.png', 'warm-snow/tasks-achievements.png', 'warm-snow/tasks-close.png',
        'warm-snow/daily-relic-row.png', 'warm-snow/daily-monster-row.png', 'warm-snow/daily-claim.png', 'warm-snow/daily-claimed.png',
        'warm-snow/reward-snowflake.png', 'warm-snow/reward-confirm.png',
        'warm-snow/motion-slide.png', 'warm-snow/motion-jump.png', 'warm-snow/motion-down.png', 'warm-snow/motion-up.png',
        'warm-snow/skill-flight-ready.png', 'warm-snow/skill-flight-dark.png', 'warm-snow/skill-shadow.png', 'warm-snow/skill-swords.png', 'warm-snow/skill-swords-cooldown-top.png',
        'warm-snow/result-title.png', 'warm-snow/result-return.png', 'warm-snow/talent-life.png',
        'warm-snow/talent-return.png', 'warm-snow/exit-title.png', 'warm-snow/exit-temporary.png',
        'warm-snow/talent-upgrade.png', 'warm-snow/talent-cost-soul.png', 'warm-snow/talent-zero.png', 'warm-snow/talent-wallet.png',
        'warm-snow/solo.png', 'warm-snow/temple.png', 'warm-snow/statue-seven.png', 'warm-snow/statue-figure.png',
        'warm-snow/school-title.png', 'warm-snow/school-shadow.png', 'warm-snow/school-select.png',
        'warm-snow/school-close.png', 'warm-snow/school-confirm-title.png', 'warm-snow/school-confirm.png',
        'warm-snow/temple-gate.png', 'warm-snow/room-time.png', 'warm-snow/room-blue.png',
        'warm-snow/room-menu.png', 'warm-snow/room-chest.png', 'warm-snow/room-soul-vessel.png', 'warm-snow/loot-book.png',
        'warm-snow/loot-relic.png', 'warm-snow/book-title.png', 'warm-snow/book-confirm.png',
        'warm-snow/book-empty.png', 'warm-snow/book-vigor.png', 'warm-snow/book-under.png',
        'warm-snow/book-fly.png', 'warm-snow/book-frenzy.png', 'warm-snow/book-defense.png', 'warm-snow/gear-page.png',
        'warm-snow/gear-menu.png', 'warm-snow/gear-close.png', 'warm-snow/gear-pick.png', 'warm-snow/gear-current-empty.png',
        'warm-snow/gear-empty.png', 'warm-snow/portal-relic.png', 'warm-snow/portal-book.png',
        'warm-snow/portal-soul.png', 'warm-snow/label-boss.png', 'warm-snow/label-guardian.png',
        'warm-snow/label-thunder.png', 'warm-snow/label-bat.png', 'warm-snow/warning-title.png',
        'warm-snow/warning-go.png',
        'warm-snow/boss-confirm-title.png', 'warm-snow/boss-confirm-prompt.png', 'warm-snow/boss-confirm-enter.png',
        'training-title.png', 'training-parameters.png', 'startup-home.png', 'battle-slide.png',
        'battle-down.png', 'battle-jump.png', 'battle-up.png', 'startup-network.png', 'startup-login.png',
        'startup-server.png', 'startup-hall-title.png', 'startup-hall-bounty.png',
        'startup-restart-title.png', 'startup-restart-message.png', 'startup-restart-button.png',
        'startup-update-title.png', 'startup-update-download.png', 'startup-update-confirm.png',
        'board-title.png', 'refresh.png', 'prepared.png', 'ready.png', 'result-title.png',
        'result-confirm.png', 'rank-s.png', 'hayabusa-player.onnx', 'hayabusa-player.json',
        'hayabusa-detector.onnx', 'hayabusa-detector.json',
        'hayabusa-name.png', 'hayabusa-portrait.png', 'hayabusa-shadow-name.png', 'hayabusa-shadow-portrait.png',
        'hayabusa-down.png', 'hayabusa-right-up.png', 'hayabusa-right-jump.png', 'hayabusa-right-jump-live.png',
        'weapon-ready.png', 'hayabusa-charge-stance.png', 'hayabusa-charge-feet.png', 'hayabusa-relay-dragon.png',
        'daily-cleanup/monthly-sidebar.png', 'daily-cleanup/monthly.png', 'daily-cleanup/home-monthly.png', 'daily-cleanup/check.png',
        'daily-cleanup/reward-continue.png', 'daily-cleanup/reward.png', 'daily-cleanup/confirm.png',
        'daily-cleanup/reward-banner.png', 'daily-cleanup/home.png', 'daily-cleanup/summon.png',
        'daily-cleanup/summon-guide.png', 'daily-cleanup/guide-next.png', 'daily-cleanup/guide-prev.png',
        'daily-cleanup/weapon-result-confirm.png', 'daily-cleanup/weapon-result-repeat.png', 'daily-cleanup/curse-result-repeat.png',
        'daily-cleanup/weapon.png', 'daily-cleanup/vault.png',
        'daily-cleanup/weapon-entry.png', 'daily-cleanup/gold-vault-entry.png', 'daily-cleanup/weapon-free.png', 'daily-cleanup/curse.png',
        'daily-cleanup/curse-free.png', 'daily-cleanup/prayer.png', 'daily-cleanup/blessing-free.png',
        'daily-cleanup/family-welcome-members.png', 'daily-cleanup/family.png',
        'daily-cleanup/winter-signin-title.png', 'daily-cleanup/winter-signin-entry.png', 'daily-cleanup/winter-signin-check.png',
        'daily-cleanup/winter-signin-gift.png', 'daily-cleanup/winter-signin-reward-confirm.png',
        'daily-cleanup/festival-free.png', 'daily-cleanup/festival-close.png', 'daily-cleanup/festival-sold.png',
        'daily-cleanup/house.png', 'daily-cleanup/house-complete.png',
        'daily-cleanup/house-rice-shortage.png', 'daily-cleanup/house-cancel.png', 'daily-cleanup/house-confirm.png',
        'daily-cleanup/house-idle.png', 'daily-cleanup/house-picker.png', 'daily-cleanup/house-start.png', 'daily-cleanup/house-fee.png',
        'daily-cleanup/friend-home-label.png', 'daily-cleanup/home-activities-caption.png', 'daily-cleanup/home-pet-caption.png',
        'daily-cleanup/friend-home.png', 'daily-cleanup/friend-guide.png', 'daily-cleanup/friend-list.png',
        'daily-cleanup/friend-inbox-entry.png', 'daily-cleanup/friend-rice-title.png',
        'daily-cleanup/friend-rice-return.png', 'daily-cleanup/friend-rice-collect.png',
        'daily-cleanup/friend-rice-envelope.png', 'daily-cleanup/friend-rice-claim.png', 'daily-cleanup/friend-row-gift.png',
        'daily-cleanup/pet-exp-reward.png', 'daily-cleanup/pet-home-label.png',
        'daily-cleanup/nav-abyss-title.png', 'daily-cleanup/nav-abyss-back.png',
        'daily-cleanup/nav-pet-title.png', 'daily-cleanup/nav-pet-back.png',
        'daily-cleanup/nav-quiz-title.png', 'daily-cleanup/nav-quiz-back.png',
        'daily-cleanup/rank.png', 'daily-cleanup/rank-preview.png',
        'daily-cleanup/rank-current-preview-corner.png', 'daily-cleanup/rank-current-preview-paper.png', 'daily-cleanup/rank-preview-next.png',
        'daily-cleanup/rank-daily-heading.png', 'daily-cleanup/rank-story-heading.png', 'daily-cleanup/rank-current-tier.png',
        'daily-cleanup/hall.png', 'daily-cleanup/trial-hall-title.png', 'daily-cleanup/trial.png',
        'daily-cleanup/food-4.png', 'daily-cleanup/food-9.png',
        'daily-cleanup/shop.png', 'daily-cleanup/limited-shop.png', 'daily-cleanup/daily-shop.png',
        'daily-cleanup/bounty-tab.png', 'daily-cleanup/shop-guide.png', 'daily-cleanup/shop-stone-guide.png',
        'daily-cleanup/coin-buy.png', 'daily-cleanup/coin-slot.png', 'daily-cleanup/coin-bounty.png',
        'daily-cleanup/purchase-label.png',
        'daily-cleanup/coin-store.png', 'daily-cleanup/coin-spent.png', 'daily-cleanup/bounty-d-title.png', 'daily-cleanup/bounty-c-title.png',
        'daily-cleanup/duel-arena-menu.png', 'daily-cleanup/arena-previous-coins-title.png',
        'daily-cleanup/arena-previous-coins-label.png',
        'daily-cleanup/mail-title.png', 'daily-cleanup/mail-empty.png', 'daily-cleanup/mail-claim.png', 'daily-cleanup/mail-claimed.png',
        'daily-cleanup/mail-bulk.png', 'daily-cleanup/mail-no-attachment.png',
        'daily-cleanup/mail-payout.png', 'daily-cleanup/mail-confirm.png', 'regional-boss/home-chat.png',
        'family-boss/board-title.png', 'family-boss/courtyard-entry.png', 'family-boss/courtyard-entry-warm.png', 'family-boss/room-title.png',
        'family-boss/room-wait.png', 'family-boss/invite-slot.png', 'family-boss/victory.png',
        'family-boss/weekly-complete.png', 'abyss/result-continue.png',
        'workshop/home-entry.png', 'workshop/hall-card.png', 'workshop/title.png',
        'workshop/tab.png', 'workshop/challenges.png', 'workshop/task-icon.png',
        'workshop/challenge.png', 'workshop/tasks.png', 'workshop/ten-games.png',
        'workshop/claimed.png', 'workshop/detail.png', 'workshop/solo.png', 'workshop/challenge-ended.png',
        'weekend-oni/hall-card.png', 'weekend-oni/hall-open.png', 'weekend-oni/intro.png',
        'weekend-oni/enter.png', 'weekend-oni/lobby-title.png', 'weekend-oni/lobby-ranks.png',
        'weekend-brawl/hall-card.png', 'weekend-brawl/intro-title.png', 'weekend-brawl/intro-enter.png',
        'weekend-brawl/guide-first.png', 'weekend-brawl/guide-next.png', 'weekend-brawl/lobby-title.png',
        'weekend-brawl/start.png', 'weekend-brawl/queue.png', 'weekend-brawl/match-title.png',
        'weekend-brawl/match-confirm.png', 'weekend-brawl/prepare.png', 'weekend-brawl/deck.png',
        'weekend-brawl/track-flag.png', 'weekend-brawl/relay-title.png', 'weekend-brawl/relay-skip.png',
        'weekend-brawl/trail-finish.png', 'weekend-brawl/trail-return.png', 'weekend-brawl/battle-end.png',
        'weekend-brawl/end-continue.png', 'weekend-brawl/result-points.png', 'weekend-brawl/result-confirm.png',
        'weekend-brawl/deck-timer.png', 'weekend-brawl/deck-empty.png', 'weekend-brawl/equip-card.png',
        'weekend-brawl/card-shield.png', 'weekend-brawl/card-ice.png', 'weekend-brawl/card-substitute.png',
        'weekend-brawl/card-ghost.png', 'weekend-brawl/card-charge.png', 'weekend-brawl/card-barrage.png',
        'weekend-brawl/card-trap.png', 'weekend-brawl/card-break.png',
        'weekend-brawl/shop-title.png', 'weekend-brawl/shop-coin.png',
        'weekend-brawl/shop-card-strength.png', 'weekend-brawl/shop-card-shield.png', 'weekend-brawl/shop-card-ice.png',
        'weekend-brawl/shop-card-substitute.png', 'weekend-brawl/shop-card-regeneration.png',
        'weekend-brawl/shop-card-ghost.png', 'weekend-brawl/shop-card-meditation.png',
        'weekend-obstacles/spike.png', 'weekend-brawl/jump-rabbit.png',
        'weekend-rope/platform-grass.png', 'weekend-rope/platform-snow.png',
        'weekend-brawl/chest-help.png', 'weekend-brawl/chest-title.png', 'weekend-brawl/chest-silver.png',
        'weekend-brawl/chest-ready.png', 'weekend-brawl/chest-reward.png', 'weekend-brawl/chest-confirm.png',
        'bounty-daily/channel-selector.png', 'bounty-daily/channel-team.png', 'bounty-daily/channel-race.png',
        'bounty-daily/channel-family.png', 'bounty-daily/channel-send.png',
        'bounty-combat/boss-portrait-frame.png', 'bounty-combat/boss-level-label.png',
        'ninjutsu-icon.png', 'ninjutsu-hand.png', 'xumi/red-ninjutsu.png',
        'bounty-daily/order-title.png', 'bounty-daily/order-locked-title.png',
        'bounty-daily/join-daily.png', 'bounty-daily/order-join-success.png',
        'bounty-daily/order-join-started.png',
        'regional-boss/join-button.png', 'regional-boss/join-room-failed.png', 'regional-boss/leader-stage.png',
        'join.png', 'join-bottom.png', 'join-disbanded.png', 'join-closed.png', 'battle-word.png',
        'menu-title.png', 'menu-reverse.png', 'startup-retry.png', 'result-boss.png',
        'invite-accept.png', 'invite-decline.png', 'invite-label.png', 'invite-family-boss-title.png', 'invite-family-label.png',
        'bounty-daily/hub-title.png', 'bounty-daily/daily-title.png',
        'bounty-daily/tasks-title.png', 'bounty-daily/tasks-close.png',
        'bounty-daily/grade-title.png', 'bounty-daily/free-title.png', 'bounty-daily/free-claim.png',
        'bounty-daily/own-empty.png', 'bounty-daily/leave-title.png', 'bounty-daily/leave-room-context.png',
        'bounty-daily/room-footer.png', 'bounty-daily/minimum-players.png', 'bounty-daily/invite-slot.png', 'bounty-daily/recruit-invite.png',
        'bounty-daily/recruit-offline.png',
        'bounty-daily/order-locked.png', 'bounty-daily/daily-result-title.png', 'bounty-daily/order-result-title.png',
        'bounty-daily/defeat-confirm.png', 'bounty-daily/defeat-damage.png',
        'bounty-daily/reward-blank-title.png', 'bounty-daily/reward-blank-close.png', 'hayabusa-defeat.png',
        'hayabusa-victory.png', 'hayabusa-result-name.png', 'hayabusa-shadow-result-name.png', 'hayabusa-training-relay-free.png',
        'hayabusa-training-win-stamp.png', 'hayabusa-training-win-title.png',
        'bounty-daily/grade-D.png', 'bounty-daily/grade-A.png', 'bounty-daily/room-grade-D.png', 'bounty-daily/room-grade-A.png',
        'bounty-daily/rank-A.png', 'bounty-daily/result-grade-D.png', 'bounty-daily/room-grade-S.png',
        'intelligence/navigation-home.png', 'intelligence/navigation-home-summon.png',
        'intelligence/home-title.png', 'intelligence/hall-title.png', 'intelligence/start.png',
        'intelligence/daily-title.png', 'intelligence/achievement-title.png',
        'intelligence-tasks/reward-title.png', 'intelligence-tasks/reward-medal.png',
        'intelligence-tasks/reward-medal-daily.png', 'intelligence-tasks/reward-confirm.png',
        'intelligence-tasks/claim-label.png', 'intelligence-tasks/claimed-label.png',
        'family-war/list-back.png', 'family-war/list-flag.png', 'family-war/all-join.png', 'family-war/enter.png',
        'family-war/battle-chest.png', 'family-war/remaining.png', 'family-war/empty-slot.png',
        'family-war/preparation.png', 'family-war/single-format.png',
        'family-war/lock-title.png', 'family-war/lock-window.png', 'family-war/join-slot.png'
    )
    # Snow and shared ninjutsu cues evolve together. Ship the entire declared profile.
    $assetManifest = Get-Content -LiteralPath (Join-Path $root 'assets/asset-manifest.json') -Raw | ConvertFrom-Json
    $assets += $assetManifest.files | ForEach-Object { $_.path } |
        Where-Object { ($_ -like 'warm-snow/*.png' -or $_ -like 'ninjutsu-*.png') -and $_ -notin $assets }
    $assets += [IO.Directory]::EnumerateFiles((Join-Path $root 'assets/intelligence-battle'), '*.png') |
        ForEach-Object { "intelligence-battle/$([IO.Path]::GetFileName($_))" }
    $assets += [IO.Directory]::EnumerateFiles((Join-Path $root 'assets/xumi'), '*.png') |
        ForEach-Object { "xumi/$([IO.Path]::GetFileName($_))" } | Where-Object { $_ -notin $assets }
    foreach ($group in 'cards', 'ninjutsu') {
        $assets += [IO.Directory]::EnumerateFiles((Join-Path $root "assets/abyss/$group"), '*.png') |
            ForEach-Object { "abyss/$group/$([IO.Path]::GetFileName($_))" }
    }
    foreach ($asset in $assets) {
        $target = Join-Path $worker "assets/$asset"
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        [IO.File]::Copy((Join-Path $root "assets/$asset"), $target, $true)
    }
    & $Python -m tools.models.stage_intelligence_portraits assets (Join-Path $worker 'assets')
    if ($LASTEXITCODE -ne 0) { throw 'Intelligence portrait resources could not be prepared.' }
    & $Python -m tools.models.stage_weekend_matcher assets (Join-Path $worker 'assets/weekend-matcher')
    if ($LASTEXITCODE -ne 0) { throw 'Weekend matcher resources could not be prepared.' }
    & $Python -m tools.models.stage_hayabusa_boards assets (Join-Path $worker 'assets')
    if ($LASTEXITCODE -ne 0) { throw 'Hayabusa formation resources could not be prepared.' }
    & $Python -m tools.models.stage_ocr_models (Join-Path $worker 'assets/ocr/ppocrv6-small')
    if ($LASTEXITCODE -ne 0) { throw 'OnnxOCR resources could not be prepared.' }
    & (Join-Path $worker 'Ninja3Worker.exe') --help
    if ($LASTEXITCODE -ne 0) { throw 'Published Worker startup failed.' }
    Write-Output $destination
}
finally {
    Pop-Location
}
