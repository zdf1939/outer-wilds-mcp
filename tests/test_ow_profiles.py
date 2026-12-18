import hashlib
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import ow_profiles as profiles
import service


class SwitchTests(unittest.TestCase):
    def setUp(self):
        self.base = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.game = self.base / "Outer Wilds"
        self.steam = self.base / "Steam"
        self.vault = self.base / "Outer Wilds MCP Profiles"
        self.saves = self.game / "SteamSaves"
        self.saves.mkdir(parents=True)
        self.stamp(1)
        self.primary = {"slot.owprofile": b"index", "slot/data.owsave": b"progress", "slot/player.owsett": b"prefs"}
        self.cache(1, self.primary)
        self.restore()
        self.local(b"progress")

    def stamp(self, account):
        (self.saves / "steam_autocloud.vdf").write_text(f'"accountid" "{account}"')

    def cache(self, account, entries):
        cache = self.steam / f"userdata/{account}/753640/remotecache.vdf"
        cache.parent.mkdir(parents=True, exist_ok=True)
        cache.write_text('"753640"\n{\n' + "".join(
            f'"Mobius Digital/Outer Wilds/SteamSaves/{key}"\n{{"sha" "{hashlib.sha1(value).hexdigest()}" '
            '"syncstate" "1" "persiststate" "0"}\n' for key, value in entries.items()) + "}")

    def restore(self):
        for name, value in self.primary.items():
            self.put("SteamSaves/" + name, value)

    def put(self, name, value):
        path = self.game / name
        path.parent.mkdir(exist_ok=True, parents=True)
        path.write_bytes(value)

    def local(self, data):
        for name in ["SteamSaves/slot/graphics.owsett", "SteamSaves/slot/input_new.owsett",
                     "Backup/slot/data.owsave", "Temp/slot/scratch"]:
            self.put(name, data)

    def remove_primary(self):
        for name in self.primary:
            (self.saves / name).unlink()

    def prepare(self, account):
        profiles.prepare_profile(self.game, self.steam, account)

    def test_no_cross_account_before_steam_finishes(self):
        with self.assertRaises(profiles.ProfileError):
            self.prepare(2)
        self.stamp(2)
        with self.assertRaises(profiles.ProfileError):
            self.prepare(2)
        self.assertFalse(self.vault.exists())
        self.assertEqual((self.saves / "slot/data.owsave").read_bytes(), b"progress")

    def test_auto_cloud_swap_then_same_profile_name_round_trip(self):
        self.remove_primary()
        self.stamp(2)
        self.prepare(2)
        self.assertEqual(profiles.inventory(self.game), ({}, {}))
        self.assertEqual(len(profiles.parked(self.vault, profiles.account_key(1))), 4)
        self.local(b"B")
        self.stamp(1)
        self.restore()
        self.prepare(1)
        self.prepare(1)
        self.assertEqual({p.read_bytes() for p in profiles.inventory(self.game)[1].values()}, {b"progress"})
        self.assertEqual((self.saves / "slot/data.owsave").read_bytes(), b"progress")
        self.remove_primary()
        self.stamp(2)
        self.prepare(2)
        self.assertEqual({p.read_bytes() for p in profiles.inventory(self.game)[1].values()}, {b"B"})

    def test_unknown_initial_owner_is_not_adopted(self):
        self.local(b"unknown")
        self.prepare(1)
        self.assertEqual(len(profiles.parked(self.vault, "unassigned")), 4)
        self.assertFalse(profiles.inventory(self.game)[1])

    def test_changed_or_missing_cloud_file_and_link_block(self):
        self.put("SteamSaves/slot/data.owsave", b"modified")
        with self.assertRaises(profiles.ProfileError):
            self.prepare(1)
        self.restore()
        (self.saves / "slot/player.owsett").unlink()
        with self.assertRaises(profiles.ProfileError):
            self.prepare(1)
        self.restore()
        (self.base / "alias").hardlink_to(self.game / "Backup/slot/data.owsave")
        with self.assertRaises(profiles.ProfileError):
            self.prepare(1)
        self.assertFalse(self.vault.exists())

    def test_interrupted_switch_is_resumable(self):
        self.prepare(1)
        self.remove_primary()
        self.stamp(2)
        move = profiles.move

        def partial(files, destination):
            if files:
                key = next(iter(files))
                move({key: files[key]}, destination)
                raise PermissionError()

        with patch.object(profiles, "move", partial), self.assertRaises(PermissionError):
            self.prepare(2)
        self.prepare(2)
        self.stamp(1)
        self.restore()
        with patch.object(profiles, "move", partial), self.assertRaises(PermissionError):
            self.prepare(1)
        self.prepare(1)
        self.assertEqual(len(profiles.inventory(self.game)[1]), 4)

    def test_login_changed_before_process_start(self):
        a, b = (self.steam, 42, 1), (self.steam, 43, 2)
        with patch.object(profiles, "session", side_effect=[a, a, b]), \
                patch.object(profiles, "marker", return_value=profiles.account_key(1)), \
                patch.object(profiles.time, "sleep"), patch.object(profiles, "prepare_profile") as prepare, \
                patch.object(profiles.subprocess, "Popen") as spawn:
            with self.assertRaises(profiles.ProfileError):
                profiles.launch()
            prepare.assert_called_once()
            spawn.assert_not_called()

    def test_setup_only_on_empty_title(self):
        saves = self.base / "AppData/LocalLow/Mobius Digital/Outer Wilds/SteamSaves"
        saves.mkdir(parents=True)
        info = dict(bridge_version=service.VERSION, game_scene="loading")
        with patch.object(Path, "home", return_value=self.base), patch.object(service, "request") as request:
            request.return_value = {"structuredContent": {"status": "loading"}}
            self.assertFalse(service.waiting_for_profile(info))
            request.return_value = {"structuredContent": {"status": "title", "expedition": None}}
            self.assertTrue(service.waiting_for_profile(info))
            (saves / "slot.owprofile").touch()
            self.assertFalse(service.waiting_for_profile(info))

    def test_stale_marker_can_open_details_only(self):
        current = self.steam, 43, 2
        with patch.object(profiles, "session", return_value=current), \
                patch.object(profiles, "marker", return_value=profiles.account_key(1)), \
                patch.object(profiles.time, "sleep"), patch.object(Path, "home", return_value=self.base), \
                patch.object(profiles.subprocess, "Popen") as spawn:
            with self.assertRaises(profiles.ProfileError):
                profiles.launch()
            self.assertEqual(spawn.call_count, 1)
            self.assertEqual(spawn.call_args.args[0][1:], ["steam://nav/games/details/753640"])
            self.assertFalse(self.vault.exists())
