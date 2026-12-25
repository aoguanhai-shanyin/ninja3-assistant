"""Build and verify an activity DLL against the selected managed Worker."""
import argparse
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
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
DAILY_BOUNTY_SOURCES = ("Activities/Bounty/DailyBounty.cs", "Activities/Bounty/BountyTeamRoomPage.cs")
ABYSS_DUNGEON_SOURCES = (
    "Activities/Abyss/AbyssScreen.cs", "Activities/Abyss/AbyssDungeonCombat.cs",
    "Activities/Weekend/RaceAvoidance.cs", "Combat/BattleCardBelt.cs",
)
WARM_SNOW_COMBAT_SOURCES = (
    "Activities/WarmSnow/WarmSnowCombat.cs", "Activities/WarmSnow/WarmSnowRopeDodge.cs",
    "Activities/WarmSnow/WarmSnowSchoolSkills.cs", "Activities/WarmSnow/WarmSnowGuanri.cs",
)
SOURCES = {
    "family-boss": ("Activities/Family/FamilyBoss.cs", FAMILY_COURTYARD_SOURCE, "Activities/Bounty/BountyRecruitment.cs"),
    "family-boss-invite": ("Activities/Family/FamilyBoss.cs", FAMILY_COURTYARD_SOURCE),
    "bounty": DAILY_BOUNTY_SOURCES,
    "bounty_s": DAILY_BOUNTY_SOURCES,
    "bounty_order": DAILY_BOUNTY_SOURCES,
    "bounty-invite": DAILY_BOUNTY_SOURCES,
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
    "house": ("Activities/Daily/HouseTraining.cs", "Activities/Daily/DailyCountdown.cs"),
    "friend_rice": ("Activities/Daily/FriendRice.cs",),
    "village": ("Activities/Daily/VillageSweep.cs",),
    "rank": ("Activities/Daily/RankRewards.cs",),
    "pet_feed": ("Activities/Daily/PetPatrol.cs", "Activities/Daily/DailyCountdown.cs"),
    "arena_reward": ("Activities/Daily/ArenaRewards.cs",),
    "arena_gale": ("Activities/Daily/ArenaGale.cs",),
    "budo": ("Activities/Budo/BudoActivity.cs", "Activities/Budo/BudoPage.cs"),
    "landlady_quiz": ("Activities/Daily/LandladyQuiz.cs",),
    "abyss": ("Activities/Abyss/AbyssPreparation.cs", *ABYSS_DUNGEON_SOURCES),
    "xumi": (
        "Activities/Xumi/XumiTrials.cs", "Activities/Xumi/XumiScreen.cs", "Activities/Xumi/XumiCombat.cs",
        "Combat/RopeBossAvoidance.cs", "Activities/Xumi/XumiCrow.cs", "Activities/Xumi/XumiGhost.cs",
    ),
    "weekend-rotation": ("Activities/Weekend/WeekendRotation.cs", "Activities/Weekend/WeekendRaceGuide.cs"),
    "brawl": (
        "Activities/Weekend/WeekendBrawl.cs", "Activities/Weekend/RaceAvoidance.cs",
        "Activities/Weekend/WeekendRopeTraversal.cs", "Combat/BattleCardBelt.cs",
    ),
    "oni": (
        "Activities/Weekend/WeekendOni.cs", "Activities/Weekend/WeekendOniPages.cs",
        "Activities/Weekend/WeekendOniBattle.cs", "Activities/Weekend/WeekendOniLobby.cs",
    ),
    "multiplayer": (
        "Activities/Weekend/WeekendRaceGuide.cs", "Activities/Weekend/RaceSprings.cs",
        "Activities/Weekend/RaceBlades.cs", "Activities/Weekend/RaceBoard.cs",
        "Activities/Weekend/RaceSeaLane.cs", "Activities/Weekend/RaceSeaBoard.cs",
        "Activities/Weekend/RaceSeaPierTraps.cs", "Activities/Weekend/RaceBambooLane.cs", "Activities/Weekend/RaceBambooKite.cs",
        "Activities/Weekend/RaceBambooLaunch.cs",
        "Activities/Weekend/RaceBambooDeck.cs", "Activities/Weekend/RaceMountainRope.cs",
        "Activities/Weekend/RaceSeaVolley.cs", "Activities/Weekend/RaceMountainHand.cs",
        "Activities/Weekend/RaceMountainGap.cs", "Activities/Weekend/RaceMountainLaunch.cs",
        "Activities/Weekend/RaceSeaObstacles.cs",
        "Activities/Weekend/RaceSpectator.cs",
        "Activities/Weekend/RaceMountainFork.cs",
        "Activities/Weekend/WeekendRace.cs", "Activities/Weekend/WeekendScreen.cs", "Activities/Weekend/RaceAvoidance.cs",
    ),
    "samescreen": (
        "Activities/Weekend/WeekendRaceGuide.cs", "Activities/Weekend/RaceSprings.cs",
        "Activities/Weekend/RaceBlades.cs", "Activities/Weekend/RaceBoard.cs",
        "Activities/Weekend/RaceSeaLane.cs", "Activities/Weekend/RaceSeaBoard.cs",
        "Activities/Weekend/RaceSeaPierTraps.cs", "Activities/Weekend/RaceBambooLane.cs", "Activities/Weekend/RaceBambooKite.cs",
        "Activities/Weekend/RaceBambooLaunch.cs",
        "Activities/Weekend/RaceBambooDeck.cs", "Activities/Weekend/RaceMountainRope.cs",
        "Activities/Weekend/RaceSeaVolley.cs", "Activities/Weekend/RaceMountainHand.cs",
        "Activities/Weekend/RaceMountainGap.cs", "Activities/Weekend/RaceMountainLaunch.cs",
        "Activities/Weekend/RaceSeaObstacles.cs",
        "Activities/Weekend/RaceSpectator.cs",
        "Activities/Weekend/RaceMountainFork.cs",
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
        "Activities/WarmSnow/WarmSnowSafeRoom.cs",
        "Activities/WarmSnow/WarmSnowTalentFlow.cs", "Activities/WarmSnow/WarmSnowReturnFlow.cs",
        *WARM_SNOW_COMBAT_SOURCES,
    ),
    "warm_snow_multi": ("Activities/WarmSnow/WarmSnowMultiplayer.cs", *WARM_SNOW_COMBAT_SOURCES),
}


def worker_layout(worker, *, expected_ids=None):
    output = subprocess.check_output([worker, "--mode", "activity-abi"], encoding="utf-8")
    events = {event["event"]: event["value"] for event in map(json.loads, output.splitlines())}
    if expected_ids is not None:
        registered = set(events["activity-ids"])
        if registered != expected_ids:
            raise ValueError(f"Activity sources missing for {sorted(registered - expected_ids)}; "
                             f"unregistered build IDs {sorted(expected_ids - registered)}")
    layout = events.get("activity-layout", "flat")
    if layout not in ("flat", "mvid-v1"):
        raise ValueError(f"Unsupported Worker activity layout: {layout}")
    return str(UUID(events["activity-abi"])), layout


def worker_abi(worker, *, expected_ids=None):
    return worker_layout(worker, expected_ids=expected_ids)[0]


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


def _replace(target, data):
    target.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=target.parent) as scratch:
        staged = Path(scratch) / target.name
        staged.write_bytes(data)
        os.replace(staged, target)


@contextmanager
def _activity_lock(path):
    # Serialize writers, including installation for older flat-layout Workers.
    # Closing the handle releases the OS lock even after an interrupted build.
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("a+b") as lock:
        if os.name == "nt":
            import msvcrt
            lock.seek(0)
            msvcrt.locking(lock.fileno(), msvcrt.LK_LOCK, 1)
        else:
            import fcntl
            fcntl.flock(lock, fcntl.LOCK_EX)
        yield


class ActivityStore:
    """One active and one verified rollback image per activity and Worker build."""

    def __init__(self, worker, activity, abi, layout, root):
        self.worker, self.activity, self.abi, self.layout = worker, activity, abi, layout
        self.legacy = root / (activity + ".dll")
        self.target = root / abi / self.legacy.name if layout == "mvid-v1" else self.legacy
        self.disabled = self.target.with_suffix(".builtin")
        self.previous = root / abi / "previous" / self.legacy.name
        self.lock = root / ("." + activity + ".lock")

    def _selected(self):
        if self.target.is_file():
            return self.target
        if self.layout == "mvid-v1" and not self.disabled.exists() and self.legacy.is_file():
            return self.legacy
        return None

    def _valid(self, path):
        result = subprocess.run([self.worker, "--mode", "verify-activity", "--activity", self.activity,
                                 "--plugin", path], capture_output=True)
        return result.returncode == 0

    def versions(self):
        def inspect(path):
            if path is None or not path.is_file():
                return None
            return {"path": str(path), "sha256": hashlib.sha256(path.read_bytes()).hexdigest().upper(),
                    "compatible": self._valid(path)}
        selected = self._selected()
        current, previous = inspect(selected), inspect(self.previous)
        effective = "builtin"
        if current and current["compatible"]:
            effective = "legacy" if selected == self.legacy else "current"
        elif current and selected != self.legacy and previous and previous["compatible"]:
            effective = "previous"
        image = previous if effective == "previous" else current
        version = "builtin" if effective == "builtin" else "sha256:" + image["sha256"]
        return {"activity": self.activity, "abi": self.abi, "layout": self.layout,
                "onRestart": effective, "strategyVersion": f"{self.abi}:{version}",
                "selected": current, "previous": previous}

    def update(self, dll=None, *, rollback=False, builtin=False):
        if sum((dll is not None, rollback, builtin)) != 1:
            raise ValueError("Select exactly one installation, rollback or built-in strategy")
        with _activity_lock(self.lock):
            # Stage privately before checking the exact bytes that will be published.
            source = self.previous if rollback else dll
            with tempfile.TemporaryDirectory(dir=self.lock.parent) as scratch:
                staged = Path(scratch) / self.legacy.name
                if source is not None:
                    staged.write_bytes(source.read_bytes())
                    if not self._valid(staged):
                        raise ValueError(f"Cannot bind {source} to Worker {self.abi}")
                selected = self._selected()
                saved = None
                if selected is not None and self._valid(selected):
                    old = selected.read_bytes()
                    if source is not None and selected == self.target and old == staged.read_bytes():
                        return self.target
                    # Keep the rollback image recoverable if the final rename fails
                    # (e.g. another program has opened the live file exclusively).
                    if self.previous.exists():
                        saved = self.previous.read_bytes()
                    _replace(self.previous, old)
                elif selected is not None and selected == self.legacy == self.target:
                    raise ValueError("An incompatible flat override may belong to another Worker: " + str(selected))
                try:
                    if builtin:
                        # A scoped opt-out also masks a compatible legacy override. Never
                        # remove the flat file used by other Workers in this case.
                        if self.layout == "mvid-v1":
                            _replace(self.disabled, b"")
                        self.target.unlink(missing_ok=True)
                        return "builtin"
                    self.target.parent.mkdir(parents=True, exist_ok=True)
                    os.replace(staged, self.target)
                    return self.target
                except OSError:
                    if saved is not None:
                        _replace(self.previous, saved)
                    raise


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    selected = parser.add_mutually_exclusive_group(required=True)
    selected.add_argument("activity", choices=sorted(SOURCES), nargs="?")
    selected.add_argument("--all", action="store_true", help="Build and verify each activity separately")
    parser.add_argument("--worker", type=Path, default=published_worker())
    parser.add_argument("--output-dir", type=Path, default=ROOT / "build" / "activities",
                        help="Directory for verified activity DLLs (default: build/activities)")
    parser.add_argument("--dotnet", default="dotnet", help="Path to the .NET 11 SDK executable")
    action = parser.add_mutually_exclusive_group()
    action.add_argument("--install", action="store_true", help="Atomically install the verified DLL for this Worker")
    action.add_argument("--versions", action="store_true", help="Inspect current and previous overrides without building")
    action.add_argument("--rollback", action="store_true", help="Verify and restore this Worker's previous override")
    action.add_argument("--builtin", action="store_true", help="Use the built-in strategy for this Worker")
    parser.add_argument("--activity-directory", type=Path, help="Override the user activity root for isolated checks")
    args = parser.parse_args()
    if args.all and (args.install or args.rollback or args.builtin):
        parser.error("select one activity to change")
    worker = args.worker.resolve()
    if not worker.is_file() or not worker.with_name("Ninja3Worker.dll").is_file():
        parser.error(f"managed Worker executable and Ninja3Worker.dll required in {worker.parent}")
    abi, layout = worker_layout(worker, expected_ids=SOURCES.keys() if args.all else None)
    if args.install or args.versions or args.rollback or args.builtin:
        root = args.activity_directory or Path(os.environ["LOCALAPPDATA"]) / "Ninja3Assistant" / "activities"
        if args.versions:
            for activity in SOURCES if args.all else (args.activity,):
                print(json.dumps(ActivityStore(worker, activity, abi, layout, root).versions(), ensure_ascii=False))
            return
        store = ActivityStore(worker, args.activity, abi, layout, root)
        if args.rollback or args.builtin:
            try:
                print(store.update(rollback=args.rollback, builtin=args.builtin))
            except (OSError, ValueError) as error:
                parser.error(str(error))
            return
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
                try:
                    print(store.update(dll))
                except (OSError, ValueError) as error:
                    parser.error(str(error))
            artifact = destination / (activity + ".dll")
            dll.replace(artifact)
            print(artifact)


if __name__ == "__main__":
    main()
