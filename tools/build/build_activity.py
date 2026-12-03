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
SOURCES = {
    "family-boss": ("FamilyBoss",),
    "family-boss-invite": ("FamilyBoss",),
    "bounty": ("DailyBounty",),
    "bounty_s": ("DailyBounty",),
    "bounty-invite": ("DailyBounty",),
    "family-abyss": ("FamilyAbyssChallenge", "FamilyAbyssTeamList", "FamilyAbyssCards", "FamilyAbyssCardVision", "FamilyAbyssBattle", "FamilyAbyssNinjutsu", "BloodShadowLayout", "HayabusaWeapons", "AbyssScreen", "HayabusaRelayNinjutsu", "RopeBossAvoidance", "XumiCrow"),
    "family-abyss-rewards": ("FamilyAbyssChallenge", "FamilyAbyssTeamList", "FamilyAbyssCards", "FamilyAbyssCardVision", "FamilyAbyssBattle", "FamilyAbyssNinjutsu", "BloodShadowLayout", "HayabusaWeapons", "AbyssScreen", "HayabusaRelayNinjutsu", "RopeBossAvoidance", "XumiCrow"),
    "family-war": ("FamilyWarActivity",),
    "mail": ("MailboxRewards",),
    "monthly": ("MonthlySignIn",),
    "limited": ("LimitedSignIn",),
    "blessing": ("FreeDailyAttempt",),
    "weapon": ("FreeDailyAttempt",),
    "curse": ("FreeDailyAttempt",),
    "bounty_shop": ("CoinShop",),
    "daily_shop": ("CoinShop",),
    "house": ("HouseTraining",),
    "friend_rice": ("FriendRice",),
    "village": ("VillageSweep",),
    "rank": ("RankRewards",),
    "pet_feed": ("PetPatrol",),
    "arena_reward": ("ArenaRewards",),
    "landlady_quiz": ("LandladyQuiz",),
    "abyss": ("AbyssPreparation",),
    "xumi": ("XumiTrials", "XumiScreen", "XumiCombat", "RopeBossAvoidance", "XumiCrow", "XumiGhost"),
    "weekend-rotation": ("WeekendRotation",),
    "oni": ("WeekendOni", "WeekendOniPages", "WeekendOniBattle", "WeekendOniLobby"),
    "multiplayer": ("WeekendRace", "WeekendScreen", "RaceAvoidance"),
    "samescreen": ("WeekendRace", "WeekendScreen", "RaceAvoidance"),
    "intelligence": ("IntelligenceActivity", "IntelligenceStrategy"),
    "battle_pass": ("BattlePassRewards",),
    "workshop": ("CreativeWorkshop", "WorkshopCourse"),
    "regional_boss": ("RegionalBoss", "RegionalWatch"),
    "boss-profile": ("BossDodgePolicy",),
    "hayabusa": ("HayabusaTrial", "HayabusaTimedDodge", "HayabusaTeachingDodge", "HayabusaRelayNinjutsu"),
    "reverse-bounty": ("ReverseBounty",),
    "training-probe": ("TrainingProbe",),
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
        ET.SubElement(items, "Compile", Include=str(ROOT / "worker" / (source + ".cs")))
    if activity == "family-abyss":
        for icon in sorted((ROOT / "assets" / "abyss" / "ninjutsu").glob("*.png")):
            ET.SubElement(items, "EmbeddedResource", Include=str(icon),
                          LogicalName="Ninja3.Abyss.Ninjutsu." + icon.name)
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
