"""Verify Steam's own save transfer, then switch only the files it leaves behind."""

import hashlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import time
import winreg

import psutil

import tunnel


class ProfileError(RuntimeError):
    """Safe launcher messages never include profile names, account IDs or paths."""


def account_key(account):
    if not 0 < account < 0xffffffff:
        raise ProfileError("请先完成 Steam 登录。")
    return hashlib.sha256(f"outer-wilds:753640:{account}".encode("ascii")).hexdigest()


def checked(path, directory=False):
    try:
        info = path.lstat()
    except FileNotFoundError:
        return False
    expected = stat.S_ISDIR if directory else stat.S_ISREG
    if (not expected(info.st_mode) or info.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT
            or (not directory and info.st_nlink != 1)):
        raise ProfileError("发现链接或异常档案，已停止启动。")
    return True


def marker(game):
    saves = game / "SteamSaves"
    file = saves / "steam_autocloud.vdf"
    if not checked(saves, True) or not checked(file):
        return None
    ids = re.findall(r'"accountid"\s+"([0-9]+)"', file.read_text(encoding="utf-8-sig"), re.I)
    if len(ids) != 1:
        raise ProfileError("Steam 云存档标记异常。")
    return account_key(int(ids[0]))


def cloud_records(user):
    cache = user / "753640/remotecache.vdf"
    if not checked(user, True) or not checked(cache.parent, True) or not checked(cache):
        return {}
    prefix = "mobius digital/outer wilds/steamsaves/"
    records = {}
    blocks = re.findall(r'"([^"]+)"\s*\{([^{}]*)\}', cache.read_text(encoding="utf-8-sig"))
    for name, block in blocks:
        name = name.replace("\\", "/").casefold()
        if not name.startswith(prefix):
            continue
        fields = dict(re.findall(r'"(\w+)"\s*"([^"]*)"', block))
        if fields.get("persiststate") == "1":
            continue
        relative = name[len(prefix):]
        if (fields.get("syncstate") != "1" or fields.get("persiststate") != "0"
                or not re.fullmatch("[a-f0-9]{40}", fields.get("sha", "")) or relative in records):
            raise ProfileError("云存档尚未同步，已停止启动。")
        records[relative] = fields["sha"]
    return records


def inventory(game):
    # Steam owns the index, progress and player preferences. Never move these
    # or the Steam marker. A second Windows account is not needed.
    cloud, local = {}, {}
    for name in ("SteamSaves", "Backup", "Temp"):
        root = game / name
        if not checked(root, True):
            continue
        for folder, dirs, names in os.walk(root, onerror=raise_io):
            for child in dirs:
                checked(Path(folder) / child, True)
            for leaf in names:
                path = Path(folder) / leaf
                if not checked(path):
                    raise ProfileError("档案正在变化，请稍后重试。")
                relative = path.relative_to(root).as_posix().casefold()
                if name == "SteamSaves":
                    if relative == "steam_autocloud.vdf":
                        continue
                    if relative.endswith((".owprofile", ".owsave")) or leaf.lower() in ("player.owsett", "input.owsett"):
                        cloud[relative] = hashlib.sha1(path.read_bytes()).hexdigest()
                        continue
                    if leaf.lower() not in ("graphics.owsett", "input_new.owsett"):
                        raise ProfileError("发现未知存档文件，请检查游戏版本和同步状态。")
                local[path.relative_to(game).as_posix()] = path
    return cloud, local


def raise_io(error):
    raise error


def signature(files):
    return {name: hashlib.sha256(path.read_bytes()).hexdigest() for name, path in files.items()}


def initial_owner(steam, files):
    # Steam may already have parked the last login's data. Require a unique
    # profile index and matching backed-up progress for each profile.
    if not files:
        return "unassigned"
    candidates, progress = {}, {}
    for user in (steam / "userdata").iterdir():
        if not user.name.isdecimal() or not 0 < int(user.name) < 0xffffffff:
            continue
        records = cloud_records(user)
        for name in records:
            if name.endswith(".owprofile"):
                candidates.setdefault(Path(name).stem, set()).add(account_key(int(user.name)))
            if name.endswith(".owsave"):
                progress[account_key(int(user.name)), name] = records[name]
    owners = set()
    folders, verified = set(), set()
    for name, path in files.items():
        parts = Path(name).parts
        found = candidates.get(parts[1].casefold(), set()) if len(parts) == 3 else set()
        if len(found) != 1:
            return "unassigned"
        owners.update(found)
        folders.add(parts[1].casefold())
        if parts[0] == "Backup" and path.suffix.lower() == ".owsave":
            key = next(iter(found)), "/".join(parts[1:]).casefold()
            if progress.get(key) != hashlib.sha1(path.read_bytes()).hexdigest():
                return "unassigned"
            verified.add(parts[1].casefold())
    return owners.pop() if len(owners) == 1 and folders == verified else "unassigned"


def store_state(vault, owner):
    temp = vault / "owner.tmp"
    checked(temp)
    temp.write_text(json.dumps({"owner": owner}), encoding="ascii")
    temp.replace(vault / "owner.json")


def parked(vault, owner):
    slot = vault / owner
    if not checked(slot, True):
        return {}
    cloud, files = inventory(slot)
    if cloud:
        raise ProfileError("本地隔离目录中出现云存档，已停止启动。")
    return files


def move(files, destination):
    for name, path in files.items():
        target = destination / name
        target.parent.mkdir(parents=True, exist_ok=True)
        if checked(target):
            raise ProfileError("发现同名档案，已保留两个版本。")
        path.rename(target)


def prepare_profile(game, steam, account):
    target = account_key(account)
    if not checked(game.parent, True) or not checked(game, True) or marker(game) != target:
        raise ProfileError("请在 Steam 库中打开《星际拓荒》详情，等待当前账号云同步完成再试。")
    cloud, files = inventory(game)
    if cloud != cloud_records(steam / "userdata" / str(account)):
        raise ProfileError("当前存档与 Steam 同步记录不符，已停止启动。请先核实云同步。")
    vault = game.parent / "Outer Wilds MCP Profiles"
    record = vault / "owner.json"
    if not checked(vault, True):
        owner = initial_owner(steam, files)
        vault.mkdir()
        store_state(vault, owner)
    if not checked(record):
        raise ProfileError("缺少档案归属记录，已停止启动。")
    state = json.loads(record.read_text(encoding="ascii"))
    owner = state["owner"]
    if not re.fullmatch("unassigned|[0-9a-f]{64}", owner):
        raise ProfileError("档案归属记录异常。")
    partial = parked(vault, owner)
    if partial.keys() & files.keys():
        raise ProfileError("发现重复档案，已停止启动并保留两份。")
    if owner != target:
        incoming = parked(vault, target)
        move(files, vault / owner)
        if marker(game) != target or inventory(game) != (cloud, {}):
            raise ProfileError("切换期间 Steam 目录发生变化，请等待同步。")
        # Commit between parking and restoring. If interrupted, the live
        # files and the recorded owner's parked half always belong together.
        store_state(vault, target)
        expected = signature(incoming)
        move(incoming, game)
    else:
        expected = signature(files | partial)
        move(partial, game)
    after, restored = inventory(game)
    if (after != cloud or marker(game) != target or signature(restored) != expected
            or cloud_records(steam / "userdata" / str(account)) != cloud):
        raise ProfileError("档案校验失败，未启动游戏。")
    if parked(vault, "unassigned"):
        print("无法确认归属的旧文件保留在 Outer Wilds MCP Profiles/unassigned。")


def session():
    root = r"Software\Valve\Steam"
    with winreg.OpenKey(winreg.HKEY_CURRENT_USER, root) as reg:
        steam = Path(winreg.QueryValueEx(reg, "SteamPath")[0])
    with winreg.OpenKey(winreg.HKEY_CURRENT_USER, root + r"\ActiveProcess") as reg:
        pid = winreg.QueryValueEx(reg, "pid")[0]
        account = winreg.QueryValueEx(reg, "ActiveUser")[0]
    account_key(account)
    with winreg.OpenKey(winreg.HKEY_CURRENT_USER, root + r"\Apps\753640") as reg:
        busy = any(winreg.QueryValueEx(reg, name)[0] for name in ("Running", "Updating"))
    if (busy or not pid or Path(psutil.Process(pid).exe()) != steam / "steam.exe"
            or any((p.info["name"] or "").lower() in ("outerwilds.exe", "owml.launcher.exe")
                   for p in psutil.process_iter(["name"]))):
        raise ProfileError("请等待 Steam 完成登录、游戏退出和更新。")
    return steam, pid, account


def launch():
    current = session()
    steam, _, account = current
    game = Path.home() / "AppData/LocalLow/Mobius Digital/Outer Wilds"
    if marker(game) != account_key(account):
        subprocess.Popen([str(steam / "steam.exe"), "steam://nav/games/details/753640"])
        for _ in range(30):
            time.sleep(1)
            if marker(game) == account_key(account):
                break
    time.sleep(0.5)
    if session() != current:
        raise ProfileError("Steam 登录账号发生变化，请重新启动。")
    prepare_profile(game, steam, account)
    if session() != current:
        raise ProfileError("切换期间账号发生变化，已停止启动。")
    owml = tunnel.PRIVATE / "owml"
    subprocess.Popen([str(owml / "OWML.Launcher.exe")], cwd=owml,
                     env=dict(tunnel.environment(), SteamAppId="753640"), creationflags=subprocess.CREATE_NO_WINDOW)


if __name__ == "__main__":
    try:
        with tunnel.exclusive(tunnel.PRIVATE / "profile.lock", wait=False):
            launch()
    except ProfileError as error:
        sys.exit(str(error))
    except (OSError, ValueError, KeyError, TypeError, psutil.Error):
        sys.exit("无法确认 Steam 登录、云存档或文件占用状态，已停止启动。")
