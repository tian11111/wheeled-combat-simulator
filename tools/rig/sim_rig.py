#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Zero-dependency Python SDK for ``vehicle-rig-v1`` sensor and camera manifests.

Shared between simulator controllers and real-robot Python code so both read
sensor channels, hardware metadata, and camera mounts from the same JSON file.
"""

from __future__ import annotations

import copy
import json
import keyword
import pprint
import re
from collections.abc import Mapping
from pathlib import Path
from typing import Any

SCHEMA_V1 = "vehicle-rig-v1"
_SAFE_ID_RE = re.compile(r"^[A-Za-z0-9._-]+$")


def _is_safe_id(value: str) -> bool:
    return bool(value) and _SAFE_ID_RE.match(value) is not None and ".." not in value


def _candidate_roots() -> list[Path]:
    roots: list[Path] = []
    seen: set[str] = set()
    for start in (Path.cwd(), Path(__file__).resolve().parent):
        current = start
        for _ in range(8):
            key = str(current)
            if key not in seen:
                seen.add(key)
                roots.append(current)
            if current.parent == current:
                break
            current = current.parent
    return roots


def _resolve_rig_path(path_or_id: str | Path) -> Path:
    raw = str(path_or_id).strip()
    if not raw:
        raise ValueError("rig path or id must not be empty")
    direct = Path(raw)
    if direct.is_file():
        return direct.resolve()
    if not direct.is_absolute():
        for root in _candidate_roots():
            cand = root / raw
            if cand.is_file():
                return cand.resolve()
            if "/" not in raw and "\\" not in raw and _is_safe_id(raw) and not raw.lower().endswith(".json"):
                builtin = root / "rigs" / f"{raw}.json"
                if builtin.is_file():
                    return builtin.resolve()
    raise FileNotFoundError(f"vehicle rig not found: {raw!r}")


def _sanitize_const_name(channel_id: str, used: set[str]) -> str:
    split = re.sub(r"([a-z0-9])([A-Z])", r"\1_\2", channel_id)
    split = re.sub(r"([A-Z]+)([A-Z][a-z])", r"\1_\2", split)
    name = re.sub(r"[^0-9A-Za-z]+", "_", split).strip("_").upper()
    if not name:
        name = "SENSOR"
    if name[0].isdigit() or keyword.iskeyword(name):
        name = f"S_{name}"
    candidate = name
    suffix = 2
    while candidate in used:
        candidate = f"{name}_{suffix}"
        suffix += 1
    used.add(candidate)
    return candidate


class VehicleRig:
    """Validated ``vehicle-rig-v1`` manifest loaded from JSON."""

    def __init__(self, data: Mapping[str, Any], source_path: Path | None = None) -> None:
        if not isinstance(data, Mapping):
            raise ValueError("vehicle rig JSON root must be an object")

        schema = data.get("schema")
        if schema != SCHEMA_V1:
            raise ValueError(f"vehicle rig schema must be {SCHEMA_V1!r}, got {schema!r}")

        rig_id = data.get("id")
        if not isinstance(rig_id, str) or not _is_safe_id(rig_id):
            raise ValueError(
                f"vehicle rig id {rig_id!r} must be non-empty and match [A-Za-z0-9._-]+ without '..'"
            )

        name = data.get("name")
        if not isinstance(name, str) or not name.strip():
            raise ValueError(f"vehicle rig {rig_id!r}: name must be a non-empty string")

        raw_sensors = data.get("sensors", [])
        if not isinstance(raw_sensors, list):
            raise ValueError(f"vehicle rig {rig_id!r}: 'sensors' must be a list")

        sensors: list[dict[str, Any]] = []
        sensor_map: dict[str, dict[str, Any]] = {}
        for index, entry in enumerate(raw_sensors):
            if not isinstance(entry, Mapping):
                raise ValueError(f"vehicle rig {rig_id!r}: sensors[{index}] must be an object")
            ch_id = entry.get("id")
            if not isinstance(ch_id, str) or not ch_id.strip():
                raise ValueError(f"vehicle rig {rig_id!r}: sensors[{index}].id must be a non-empty string")
            if ch_id in sensor_map:
                raise ValueError(f"vehicle rig {rig_id!r}: duplicate sensor id {ch_id!r}")
            cloned = copy.deepcopy(dict(entry))
            sensors.append(cloned)
            sensor_map[ch_id] = cloned

        raw_camera = data.get("camera")
        if raw_camera is not None and not isinstance(raw_camera, Mapping):
            raise ValueError(f"vehicle rig {rig_id!r}: 'camera' must be an object or null")
        camera = copy.deepcopy(dict(raw_camera)) if isinstance(raw_camera, Mapping) else None

        camera_enabled = bool(camera and camera.get("enabled") is True)
        if not sensors and not camera_enabled:
            raise ValueError(
                f"vehicle rig {rig_id!r}: must declare at least one sensor or an enabled camera"
            )

        raw_logical = data.get("logical")
        if raw_logical is not None and not isinstance(raw_logical, Mapping):
            raise ValueError(f"vehicle rig {rig_id!r}: 'logical' must be an object or null")

        self.schema: str = schema
        self.id: str = rig_id
        self.name: str = name
        self.description: str | None = data.get("description") if isinstance(data.get("description"), str) else None
        self.collision_pack: str | None = (
            data.get("collisionPack") if isinstance(data.get("collisionPack"), str) else None
        )
        self.logical: dict[str, Any] | None = (
            copy.deepcopy(dict(raw_logical)) if isinstance(raw_logical, Mapping) else None
        )
        self.path: Path | None = source_path
        self._sensors: tuple[dict[str, Any], ...] = tuple(sensors)
        self._sensor_map: dict[str, dict[str, Any]] = sensor_map
        self._camera: dict[str, Any] | None = camera

    @classmethod
    def load(cls, path: str | Path) -> "VehicleRig":
        """Load and validate a ``vehicle-rig-v1`` manifest from a file path or built-in id."""
        resolved = _resolve_rig_path(path)
        payload = json.loads(resolved.read_text(encoding="utf-8"))
        return cls(payload, source_path=resolved)

    @property
    def sensors(self) -> list[dict[str, Any]]:
        """Return copies of all declared sensor channel definitions in manifest order."""
        return [copy.deepcopy(sensor) for sensor in self._sensors]

    @property
    def camera(self) -> dict[str, Any] | None:
        """Return a copy of the camera configuration dict, or ``None`` if omitted."""
        return copy.deepcopy(self._camera) if self._camera is not None else None

    def sensor(self, channel_id: str) -> dict[str, Any]:
        """Return a copy of the sensor definition for ``channel_id``."""
        if channel_id not in self._sensor_map:
            raise KeyError(f"unknown sensor channel {channel_id!r} in rig {self.id!r}")
        return copy.deepcopy(self._sensor_map[channel_id])

    def hardware(self, channel_id: str) -> dict[str, Any] | None:
        """Return a copy of the optional ``hardware`` metadata dict for ``channel_id``."""
        hw = self.sensor(channel_id).get("hardware")
        return copy.deepcopy(hw) if isinstance(hw, Mapping) else None

    def _check_sensor_layout(self, obs: Mapping[str, Any]) -> None:
        layout = obs.get("sensorLayout")
        if layout is None:
            return
        if not isinstance(layout, Mapping):
            raise ValueError(f"observation sensorLayout must be an object, got {type(layout).__name__}")
        channels = layout.get("channels")
        if channels is None:
            return
        if not isinstance(channels, list):
            raise ValueError("observation sensorLayout.channels must be a list")
        layout_ids: set[str] = set()
        for index, ch in enumerate(channels):
            if not isinstance(ch, Mapping) or not isinstance(ch.get("id"), str):
                raise ValueError(f"observation sensorLayout.channels[{index}] is missing string 'id'")
            layout_ids.add(ch["id"])
        rig_ids = set(self._sensor_map.keys())
        if rig_ids and layout_ids != rig_ids:
            missing = sorted(rig_ids - layout_ids)
            extra = sorted(layout_ids - rig_ids)
            raise ValueError(
                f"observation sensorLayout mismatch for rig {self.id!r}: "
                f"missing={missing}, extra={extra}"
            )

    def read_sensor(self, obs: Mapping[str, Any], channel_id: str, default: Any = None) -> Any:
        """Read ``obs['rawSensors'][channel_id]`` while checking ``obs['sensorLayout']`` consistency."""
        if not isinstance(obs, Mapping):
            raise TypeError(f"obs must be a mapping, got {type(obs).__name__}")
        if channel_id not in self._sensor_map:
            raise KeyError(f"unknown sensor channel {channel_id!r} in rig {self.id!r}")
        self._check_sensor_layout(obs)
        raw = obs.get("rawSensors")
        if not isinstance(raw, Mapping) or channel_id not in raw or raw[channel_id] is None:
            return default
        return raw[channel_id]

    def read_camera(self, obs: Mapping[str, Any]) -> tuple[Any, Any]:
        """Return ``(obs.get('camera'), obs.get('cameraMount'))``."""
        if not isinstance(obs, Mapping):
            raise TypeError(f"obs must be a mapping, got {type(obs).__name__}")
        return obs.get("camera"), obs.get("cameraMount")

    def generate_python_constants(self) -> str:
        """Generate a standalone Python constants module matching this rig 1:1."""
        used: set[str] = set()
        sensor_ids = tuple(sensor["id"] for sensor in self._sensors)
        hw_map = {sensor["id"]: sensor.get("hardware") for sensor in self._sensors}

        lines = [
            f'"""Auto-generated sensor constants for {SCHEMA_V1} rig {self.id!r}."""',
            "",
            f"RIG_ID = {self.id!r}",
            f"SENSOR_IDS = {pprint.pformat(sensor_ids, width=100)}",
            "",
            "class Sensors:",
        ]
        if self._sensors:
            for sensor in self._sensors:
                ch_id = sensor["id"]
                const_name = _sanitize_const_name(ch_id, used)
                lines.append(f"    {const_name} = {ch_id!r}")
        else:
            lines.append("    pass")

        lines.extend([
            "",
            f"SENSOR_HARDWARE = {pprint.pformat(hw_map, width=100, sort_dicts=False)}",
            "",
            f"CAMERA_MOUNT = {pprint.pformat(self._camera, width=100, sort_dicts=False)}",
            "",
        ])
        return "\n".join(lines)
