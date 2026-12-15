"""Build and verify an activity DLL against the selected managed Worker."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
from uuid import UUID
from xml.etree import ElementTree as ET

from ninja3_assistant.paths import project_root, published_worker

ROOT = project_root()
FAMILY_ABYSS_SOURCES = (
    "Activities/Abyss/FamilyAbyssChallenge.cs",
    "Activities/Abyss/FamilyAbyssTeamList.cs",
    "Activities/Abyss/FamilyAbyssCards.cs",
    "Activities/Abyss/FamilyAbyssCardVision.cs",
    "Activities/Abyss/FamilyAbyssBattle.cs",
    "Activities/Abyss/AbyssScreen.cs",
    "Activities/Hayabusa/HayabusaRelayNinjutsu.cs",
    "Combat/RopeBossAvoidance.cs",
    "Activities/Xumi/XumiCrow.cs",
    "Combat/BattleCardBelt.cs",
)
FAMILY_COURTYARD_SOURCE = "Activities/Family/FamilyCourtyardNavigation.cs"
ABYSS_DUNGEON_SOURCES = (
    "Activities/Abyss/AbyssScreen.cs", "Activities/Abyss/AbyssDungeonCombat.cs",
    "Activities/Weekend/RaceAvoidance.cs", "Combat/BattleCardBelt.cs",
)
WARM_SNOW_COMBAT_SOURCES = (
    "Activities/WarmSnow/WarmSnowCombat.cs", "Activities/WarmSnow/WarmSnowRopeDodge.cs",
    "Activities/WarmSnow/WarmSnowSchoolSkills.cs", "Activities/WarmSnow/WarmSnowGuanri.cs",
)
SOURCES = {
    "family-boss": ("Activities/Family/FamilyBoss.cs", FAMILY_COURTYARD_SOURCE),
    "family-boss-invite": ("Activities/Family/FamilyBoss.cs", FAMILY_COURTYARD_SOURCE),
    "bounty": ("Activities/Bounty/DailyBounty.cs",),
    "bounty_s": ("Activities/Bounty/DailyBounty.cs",),
    "bounty_order": ("Activities/Bounty/DailyBounty.cs",),
    "bounty-invite": ("Activities/Bounty/DailyBounty.cs",),
    "family-abyss": FAMILY_ABYSS_SOURCES,
    "family-abyss-rewards": FAMILY_ABYSS_SOURCES,
    "family-war": (
        "Activities/Family/FamilyWarActivity.cs", "Activities/Family/FamilyWarScreen.cs",
        FAMILY_COURTYARD_SOURCE, *ABYSS_DUNGEON_SOURCES,
    ),
    "mail": ("Activities/Daily/MailboxRewards.cs",),
    "monthly": ("Activities/Daily/MonthlySignIn.cs",),
    "limited": ("Activities/Daily/LimitedSignIn.cs",),
    "blessing": ("Activities/Daily/FreeDailyAttempt.cs",),
    "weapon": ("Activities/Daily/FreeDailyAttempt.cs",),
    "curse": ("Activities/Daily/FreeDailyAttempt.cs",),
    "bounty_shop": ("Activities/Daily/CoinShop.cs",),
    "daily_shop": ("Activities/Daily/CoinShop.cs",),
    "house": ("Activities/Daily/HouseTraining.cs",),
    "friend_rice": ("Activities/Daily/FriendRice.cs",),
    "village": ("Activities/Daily/VillageSweep.cs",),
    "rank": ("Activities/Daily/RankRewards.cs",),
    "pet_feed": ("Activities/Daily/PetPatrol.cs",),
    "arena_reward": ("Activities/Daily/ArenaRewards.cs",),
    "landlady_quiz": ("Activities/Daily/LandladyQuiz.cs",),
    "abyss": ("Activities/Abyss/AbyssPreparation.cs", *ABYSS_DUNGEON_SOURCES),
    "xumi": (
        "Activities/Xumi/XumiTrials.cs", "Activities/Xumi/XumiScreen.cs", "Activities/Xumi/XumiCombat.cs",
        "Combat/RopeBossAvoidance.cs", "Activities/Xumi/XumiCrow.cs", "Activities/Xumi/XumiGhost.cs",
    ),
    "weekend-rotation": ("Activities/Weekend/WeekendRotation.cs",),
    "brawl": (
        "Activities/Weekend/WeekendBrawl.cs", "Activities/Weekend/RaceAvoidance.cs",
        "Activities/Weekend/WeekendRopeTraversal.cs", "Combat/BattleCardBelt.cs",
    ),
    "oni": (
        "Activities/Weekend/WeekendOni.cs", "Activities/Weekend/WeekendOniPages.cs",
        "Activities/Weekend/WeekendOniBattle.cs", "Activities/Weekend/WeekendOniLobby.cs",
    ),
    "multiplayer": (
        "Activities/Weekend/WeekendRace.cs", "Activities/Weekend/WeekendScreen.cs", "Activities/Weekend/RaceAvoidance.cs",
    ),
    "samescreen": (
        "Activities/Weekend/WeekendRace.cs", "Activities/Weekend/WeekendScreen.cs", "Activities/Weekend/RaceAvoidance.cs",
    ),
    "intelligence": ("Activities/Intelligence/IntelligenceActivity.cs", "Activities/Intelligence/IntelligenceStrategy.cs"),
    "battle_pass": ("Activities/Daily/BattlePassRewards.cs",),
    "workshop": ("Activities/Workshop/CreativeWorkshop.cs", "Activities/Workshop/WorkshopCourse.cs"),
    "regional_boss": ("Activities/Regional/RegionalBoss.cs", "Activities/Regional/RegionalWatch.cs"),
    "boss-profile": ("Activities/BossProfile/BossDodgePolicy.cs",),
    "hayabusa": (
        "Activities/Hayabusa/HayabusaTrial.cs", "Activities/Hayabusa/HayabusaTimedDodge.cs",
        "Activities/Hayabusa/HayabusaTeachingDodge.cs", "Activities/Hayabusa/HayabusaRelayNinjutsu.cs",
    ),
    "reverse-bounty": ("Activities/Bounty/ReverseBounty.cs",),
    "training-probe": ("Diagnostics/TrainingProbe.cs",),
    "training-combat": ("Diagnostics/TrainingCombatRules.cs",),
    "warm_snow": (
        "Activities/WarmSnow/WarmSnowDaily.cs", "Activities/WarmSnow/WarmSnowClaimFlow.cs",
        "Activities/WarmSnow/WarmSnowTalentFlow.cs", "Activities/WarmSnow/WarmSnowReturnFlow.cs",
        *WARM_SNOW_COMBAT_SOURCES,
    ),
    "warm_snow_multi": ("Activities/WarmSnow/WarmSnowMultiplayer.cs", *WARM_SNOW_COMBAT_SOURCES),
}


def worker_abi(worker, *, expected_ids=None):
    output = subprocess.check_output([worker, "--mode", "activity-abi"], encoding="utf-8")
    events = {event["event"]: event["value"] for event in map(json.loads, output.splitlines())}
    if expected_ids is not None:
        registered = set(events["activity-ids"])
        if registered != expected_ids:
            raise ValueError(f"Activity sources missing for {sorted(registered - expected_ids)}; "
                             f"unregistered build IDs {sorted(expected_ids - registered)}")
    return str(UUID(events["activity-abi"]))


def write_project(project, worker, activity, abi):
    xml = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    props = ET.SubElement(xml, "PropertyGroup")
    for key, value in {
        "TargetFramework": "net11.0-windows10.0.26100.0",
        "AssemblyName": "Ninja3.Activity",
        "ImplicitUsings": "enable",
        "Nullable": "enable",
        "AllowUnsafeBlocks": "true",
        "EnableDefaultCompileItems": "false",
        # The selected policy replaces the built-in type of the same name.
        "NoWarn": "$(NoWarn);CS0436",
    }.items():
        ET.SubElement(props, key).text = value
    items = ET.SubElement(xml, "ItemGroup")
    for key, value in (("Ninja3Activity", activity), ("Ninja3WorkerMvid", abi)):
        ET.SubElement(items, "AssemblyMetadata", Include=key, Value=value)
    for name in ("Ninja3Worker", "OpenCvSharp"):
        ref = ET.SubElement(items, "Reference", Include=name)
        ET.SubElement(ref, "HintPath").text = str(worker.with_name(name + ".dll"))
        ET.SubElement(ref, "Private").text = "false"
    for source in SOURCES[activity]:
        ET.SubElement(items, "Compile", Include=str(ROOT / "worker" / source))
    ET.indent(xml)
    ET.ElementTree(xml).write(project, encoding="utf-8", xml_declaration=True)


def install(dll, activity):
    target = Path(os.environ["LOCALAPPDATA"]) / "Ninja3Assistant" / "activities" / (activity + ".dll")
    target.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=target.parent, suffix=".tmp", delete=False) as output:
        staged = Path(output.name)
    try:
        shutil.copyfile(dll, staged)
        os.replace(staged, target)
    finally:
        staged.unlink(missing_ok=True)
    return target


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    selected = parser.add_mutually_exclusive_group(required=True)
    selected.add_argument("activity", choices=sorted(SOURCES), nargs="?")
    selected.add_argument("--all", action="store_true", help="Build and verify each activity separately")
    parser.add_argument("--worker", type=Path, default=published_worker())
    parser.add_argument("--output-dir", type=Path, default=ROOT / "build" / "activities",
                        help="Directory for verified activity DLLs (default: build/activities)")
    parser.add_argument("--dotnet", default="dotnet", help="Path to the .NET 11 SDK executable")
    parser.add_argument("--install", action="store_true", help="Atomically install the verified DLL for this user")
    args = parser.parse_args()
    if args.all and args.install:
        parser.error("select one activity to install")
    worker = args.worker.resolve()
    if not worker.is_file() or not worker.with_name("Ninja3Worker.dll").is_file():
        parser.error(f"managed Worker executable and Ninja3Worker.dll required in {worker.parent}")
    abi = worker_abi(worker, expected_ids=SOURCES.keys() if args.all else None)
    destination = args.output_dir.resolve()
    destination.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=destination) as scratch:
        project = Path(scratch) / "Ninja3.Activity.csproj"
        output = project.parent / "out"
        for i, activity in enumerate(SOURCES if args.all else (args.activity,)):
            print(f"Building {activity}", flush=True)
            write_project(project, worker, activity, abi)
            build = [args.dotnet, "build", project, "-c", "Release", "-o", output, "--nologo", "-v:q"]
            if i:
                build.append("--no-restore")
            subprocess.run(build, check=True)
            dll = output / "Ninja3.Activity.dll"
            subprocess.run([worker, "--mode", "verify-activity", "--activity", activity, "--plugin", dll], check=True)
            if args.install:
                # Install from the private verified candidate even if another build targets this ID.
                print(install(dll, activity))
            artifact = destination / (activity + ".dll")
            dll.replace(artifact)
            print(artifact)


if __name__ == "__main__":
    main()
