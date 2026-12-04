"""Detached language views for user-facing robot metadata only."""

import copy
import re


ROBOTS_EN = {
    "chaos2": ("Flipper combat robot", "A low-profile robot with a curved black cover, silver side panels and a broad front flipper.", {0: "Flipper"}),
    "behemoth": ("Lifting-scoop robot", "A box-shaped industrial chassis with a black-and-yellow lifting scoop.", {0: "Lifting scoop"}),
    "huge": ("Large-wheel vertical spinner", "Two large ivory wheels support a raised body and a central vertical spinning bar.", {0: "Vertical spinning bar"}),
    "hypno_disc": ("Horizontal disc spinner", "A low silver body with a wide red-and-black spinning disc.", {0: "Horizontal spinning disc"}),
    "minotaur": ("Drum spinner", "A compact dark wedge-shaped body surrounding a bronze front drum.", {0: "Front drum"}),
    "pussycat": ("Vertical disc spinner", "A cobalt-blue pyramid body with four exposed wheels and an independent crown-shaped disc.", {0: "Crown-shaped disc"}),
    "razer": ("Piercing crusher", "A silver hooked crushing arm over a ribbed skeletal body.", {0: "Crushing arm"}),
    "sawblaze": ("Hammer-saw robot", "A dark wedge body with bright green forks and an overhead arm carrying a spinning hammer-saw.", {0: "Overhead swing arm", 1: "Hammer-saw head"}),
    "shatter": ("Omniwheel hammer robot", "Blue-and-purple mirrored armor, four angled-roller wheels and a raised silver hammer.", {0: "Overhead hammer"}),
    "tombstone": ("Horizontal bar spinner", "An open two-wheel chassis with a long horizontal spinning bar at the front.", {0: "Horizontal spinning bar"}),
}

MESSAGES_EN = {
    "等待选择对应的模型": "Waiting for the selected robot model",
    "请生成有效的拼装缩略图后再加入列表。": "Generate a valid assembly thumbnail before adding the robot to the list.",
    "请先修复重复几何或无效安装，再加入机器人列表。": "Fix overlapping geometry or invalid mounts before adding the robot to the list.",
    "可驾驶机器人只能有一个底盘。": "A drivable robot must have exactly one chassis.",
    "机器人至少需要两个驱动轮，才能进入 PLAY 或 WARS。": "A robot needs at least two driven wheels to enter PLAY or WARS.",
    "驱动轮需要直接安装到底盘。": "Driven wheels must mount directly to the chassis.",
    "轮胎需要安装在兼容轮毂上。": "Tires must mount on compatible wheel rims.",
    "轮胎和轮毂需使用相同尺寸。": "Tires and wheel rims must use the same scale.",
    "该武器缺少可执行动作，请检查零件说明。": "This weapon has no executable action; check its part manual.",
    "该武器缺少配套固定夹爪或安装组件。": "This weapon requires its matching fixed jaw or mounting component.",
    "配套下夹爪必须固定在底盘，不能随上夹爪运动。": "The matching lower jaw must be fixed to the chassis and must not move with the upper jaw.",
    "最多可加入 96 个自定义版本，请继续使用已加入的机器人。": "Up to 96 custom versions can be added; use a robot already in the list.",
    "方案已保存；加入机器人列表并完成注册后，即可进入 PLAY 或 WARS。": "Design saved. Add it to the robot list and wait for registration before entering PLAY or WARS.",
}


def language(query, header=None):
    """An explicit supported query wins; unsupported locales use Chinese."""
    values = query.get("lang")
    if values is not None:
        return values[0] if len(values) == 1 and values[0] in {"en", "zh"} else "zh"
    return header if header in {"en", "zh"} else "zh"


def present_robot(robot, locale="zh"):
    if locale != "en":
        return robot
    result = copy.deepcopy(robot)
    if result.get("custom"):
        if result.get("role") == "自组装战斗机器人":
            result["role"] = "Custom combat robot"
        match = re.fullmatch(r"([0-9]+) 个零件 · ([0-9.eE+\-]+) kg · 自定义装配", result.get("description", ""))
        if match:
            result["description"] = match[1] + " parts · " + match[2] + " kg · Custom assembly"
        labels = {}
    else:
        profile = ROBOTS_EN.get(result.get("id"))
        if profile is None:
            return result
        result["role"], result["description"], labels = profile
    for slot in result.get("weapon_slots", []):
        if not slot.get("installed"):
            slot["label"] = "Not equipped"
        elif slot.get("slot") in labels:
            slot["label"] = labels[slot["slot"]]
    return result


def message(value):
    if not isinstance(value, str):
        return value
    if value in MESSAGES_EN:
        return MESSAGES_EN[value]
    match = re.fullmatch(r"等待 (.*) 实时画面", value)
    return "Waiting for " + match[1] + " live view" if match else value


def present_response(value, route, locale="zh"):
    """Translate known display messages, never arbitrary user document text."""
    if locale != "en" or not isinstance(value, dict):
        return value
    result = dict(value)
    if "error" in result:
        result["error"] = message(result["error"])
    if route == "/api/status" and isinstance(value.get("streams"), dict):
        result["streams"] = {identity:dict(stream, message=message(stream.get("message")))
                             for identity, stream in value["streams"].items()}
    if route.startswith("/api/assembly/designs"):
        def envelope(document):
            if not isinstance(document, dict) or not isinstance(document.get("validation"), dict):
                return document
            validation = dict(document["validation"])
            if isinstance(validation.get("warnings"), list):
                validation["warnings"] = [message(text) for text in validation["warnings"]]
            return dict(document, validation=validation)
        result = envelope(result)
        if isinstance(result.get("designs"), list):
            result["designs"] = [envelope(document) for document in result["designs"]]
    return result
