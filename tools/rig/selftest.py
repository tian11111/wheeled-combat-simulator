#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Self-test for ``tools/rig/sim_rig.py`` and end-to-end ``--rig-us`` CLI wiring."""

from __future__ import annotations

import json
import math
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parents[1]
if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

from sim_rig import SCHEMA_V1, VehicleRig


def _resolve_dotnet() -> str:
    found = shutil.which("dotnet")
    if found:
        return found
    portable = Path(os.path.expandvars(r"%USERPROFILE%\AppData\Local\Programs\robot-simulator-dotnet\dotnet.exe"))
    if portable.is_file():
        return str(portable)
    raise FileNotFoundError(
        f"dotnet executable not found on PATH or at portable SDK path {portable}"
    )


def _assert_generated_constants(rig: VehicleRig) -> None:
    code = rig.generate_python_constants()
    ns: dict[str, object] = {}
    exec(compile(code, f"<rig:{rig.id}>", "exec"), ns)

    assert ns["RIG_ID"] == rig.id, (ns["RIG_ID"], rig.id)
    expected_ids = tuple(s["id"] for s in rig.sensors)
    assert ns["SENSOR_IDS"] == expected_ids, (ns["SENSOR_IDS"], expected_ids)

    sensors_cls = ns["Sensors"]
    exported = [
        getattr(sensors_cls, attr)
        for attr in dir(sensors_cls)
        if not attr.startswith("_")
    ]
    assert sorted(exported) == sorted(expected_ids), (exported, expected_ids)
    assert len(exported) == len(expected_ids), "duplicate constant value or collision"

    expected_hw = {s["id"]: s.get("hardware") for s in rig.sensors}
    assert ns["SENSOR_HARDWARE"] == expected_hw, (ns["SENSOR_HARDWARE"], expected_hw)
    assert ns["CAMERA_MOUNT"] == rig.camera, (ns["CAMERA_MOUNT"], rig.camera)


def test_builtin_rigs_and_codegen() -> None:
    wc = VehicleRig.load(REPO_ROOT / "rigs" / "wheeled-combat-11.json")
    assert wc.schema == SCHEMA_V1
    assert wc.id == "wheeled-combat-11"
    assert len(wc.sensors) == 11
    assert wc.camera is not None and wc.camera["enabled"] is True
    assert wc.sensor("gray_front")["type"] == "gray"
    assert wc.hardware("gray_front") is None
    _assert_generated_constants(wc)

    leg = VehicleRig.load(REPO_ROOT / "rigs" / "legacy-14.json")
    assert leg.schema == SCHEMA_V1
    assert leg.id == "legacy-14"
    assert len(leg.sensors) == 14
    assert leg.camera is not None and leg.camera["enabled"] is False
    _assert_generated_constants(leg)

    # Also resolve by bare built-in id.
    wc_by_id = VehicleRig.load("wheeled-combat-11")
    assert wc_by_id.id == wc.id and len(wc_by_id.sensors) == len(wc.sensors)

    # Synthetic rig with hardware metadata and tricky channel ids.
    custom = VehicleRig({
        "schema": SCHEMA_V1,
        "id": "custom-hw",
        "name": "Custom HW Rig",
        "sensors": [
            {
                "id": "0_front-ir",
                "type": "digital",
                "forward": 0.1,
                "lateral": 0.0,
                "angle": 0.0,
                "range": 1.0,
                "fov": 0.4,
                "mode": "target",
                "min": 0,
                "max": 1,
                "hardware": {"bus": "gpio", "pin": 17, "activeHigh": True},
            },
            {
                "id": "grayFront",
                "type": "gray",
                "forward": 0.08,
                "lateral": 0.0,
                "angle": 0.0,
                "range": 0.0,
                "fov": 0.0,
                "mode": "ground",
                "min": 0,
                "max": 1000,
                "hardware": {"adc": 0, "invert": False},
            },
        ],
        "camera": {
            "enabled": True,
            "preset": "mbri_yolo8",
            "mountPitch": -0.2,
            "hardware": {"device": "/dev/video0"},
        },
    })
    assert custom.hardware("0_front-ir") == {"bus": "gpio", "pin": 17, "activeHigh": True}
    _assert_generated_constants(custom)


def test_validation_and_read_sensor_checks() -> None:
    for label, bad_payload in (
        ("wrong schema", {"schema": "wrong", "id": "a", "name": "A", "sensors": [{"id": "s1"}]}),
        ("missing name", {"schema": SCHEMA_V1, "id": "a", "name": " ", "sensors": [{"id": "s1"}]}),
        ("duplicate sensor id", {"schema": SCHEMA_V1, "id": "a", "name": "A", "sensors": [{"id": "s1"}, {"id": "s1"}]}),
        ("empty rig", {"schema": SCHEMA_V1, "id": "a", "name": "A", "sensors": []}),
    ):
        try:
            VehicleRig(bad_payload)
        except ValueError:
            pass
        else:
            raise AssertionError(f"expected ValueError for {label}")

    wc = VehicleRig.load("wheeled-combat-11")
    leg = VehicleRig.load("legacy-14")

    mismatch_obs = {
        "rawSensors": {s["id"]: 0.0 for s in leg.sensors},
        "sensorLayout": {"id": "legacy14", "channels": leg.sensors},
    }
    try:
        wc.read_sensor(mismatch_obs, "gray_front")
    except ValueError as exc:
        assert "mismatch" in str(exc)
    else:
        raise AssertionError("expected sensorLayout mismatch ValueError")

    assert wc.read_sensor({}, "gray_front", default=-1.0) == -1.0
    cam, mount = wc.read_camera({"camera": {"vision_status": "no_target"}, "cameraMount": {"preset": "mbri_yolo8"}})
    assert cam == {"vision_status": "no_target"}
    assert mount == {"preset": "mbri_yolo8"}


def test_live_cli_match_roundtrip() -> None:
    cli_dll = REPO_ROOT / "src" / "Sim.Cli" / "bin" / "Debug" / "net8.0" / "Sim.Cli.dll"
    if not cli_dll.is_file():
        raise FileNotFoundError(f"Sim.Cli.dll not found at {cli_dll}; build src/Sim.Cli first")
    dotnet = _resolve_dotnet()

    probe_source = f"""
import json
import math
import sys
from pathlib import Path

sys.path.insert(0, {str(SCRIPT_DIR)!r})
from sim_rig import VehicleRig

summary_path = Path(sys.argv[1])
rig = VehicleRig.load({str((REPO_ROOT / "rigs" / "wheeled-combat-11.json").resolve())!r})
expected_ids = [s["id"] for s in rig.sensors]
ticks = 0
saw_camera_mount = None
last_sensor_keys = []
errors = []

for line in sys.stdin:
    line = line.strip()
    if not line:
        continue
    obs = json.loads(line)
    ticks += 1
    try:
        vals = {{}}
        for ch_id in expected_ids:
            val = rig.read_sensor(obs, ch_id)
            if not isinstance(val, (int, float)) or not math.isfinite(val):
                raise AssertionError(f"sensor {{ch_id}} returned non-finite value {{val!r}}")
            vals[ch_id] = val
        last_sensor_keys = list(vals.keys())
        _cam, mount = rig.read_camera(obs)
        if mount is None:
            raise AssertionError("cameraMount missing for rigged vehicle")
        saw_camera_mount = mount
    except Exception as exc:
        errors.append(str(exc))
    summary_path.write_text(json.dumps({{
        "ticks": ticks,
        "last_sensor_keys": last_sensor_keys,
        "camera_mount": saw_camera_mount,
        "errors": errors,
    }}), encoding="utf-8")
    reply = {{"v": 0.0, "w": 0.0}}
    if "requestId" in obs:
        reply["requestId"] = obs["requestId"]
    sys.stdout.write(json.dumps(reply) + "\\n")
    sys.stdout.flush()
"""

    with tempfile.TemporaryDirectory(prefix="rig-sdk-selftest-") as tmp:
        tmp_dir = Path(tmp)
        probe_path = tmp_dir / "probe.py"
        summary_path = tmp_dir / "summary.json"
        probe_path.write_text(probe_source, encoding="utf-8")

        controller_cmd = f'"{sys.executable}" -X utf8 "{probe_path}" "{summary_path}"'
        proc = subprocess.run(
            [
                dotnet,
                "exec",
                str(cli_dll),
                "match",
                "--seed", "42",
                "--duration", "1",
                "--rig-us", "wheeled-combat-11",
                "--timeout-ms", "500",
                "--controller-us", controller_cmd,
            ],
            cwd=str(REPO_ROOT),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=60,
        )
        assert proc.returncode == 0, f"Sim.Cli match failed ({proc.returncode}):\n{proc.stdout}\n{proc.stderr}"
        assert "faults(us/them)=0/0" in proc.stdout, proc.stdout
        assert summary_path.is_file(), f"probe did not write summary:\n{proc.stdout}\n{proc.stderr}"

        summary = json.loads(summary_path.read_text(encoding="utf-8"))
        assert not summary["errors"], f"probe errors: {summary['errors']}"
        assert summary["ticks"] > 0, summary
        wc = VehicleRig.load("wheeled-combat-11")
        assert summary["last_sensor_keys"] == [s["id"] for s in wc.sensors], summary
        mount = summary["camera_mount"]
        assert mount is not None
        assert mount["preset"] == wc.camera["preset"]
        assert math.isclose(mount["mountForward"], wc.camera["mountForward"], abs_tol=1e-6)
        assert math.isclose(mount["mountPitch"], wc.camera["mountPitch"], abs_tol=1e-6)
        assert math.isclose(mount["fovDeg"], wc.camera["fovDeg"], abs_tol=1e-6)


def main() -> int:
    tests = [
        ("builtin rigs & codegen", test_builtin_rigs_and_codegen),
        ("validation & read_sensor checks", test_validation_and_read_sensor_checks),
        ("live Sim.Cli match roundtrip", test_live_cli_match_roundtrip),
    ]
    for name, fn in tests:
        fn()
        print(f"[ passed] {name}")
    print(f"\n{len(tests)} passed, 0 failed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
