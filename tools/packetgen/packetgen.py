"""Generate a C# file with one packet class per table entry.

Usage:
    python packetgen.py <table> <output.cs>
"""

import re
import sys
from typing import NamedTuple, NoReturn

NAME_PATTERN = re.compile(r"[A-Z][A-Za-z0-9]*")
NUMBER_PATTERN = re.compile(r"[+-]?[0-9]+")

NAMESPACE = "Evergrove.Packets"

# table type -> (C# type, WireWriter/WireReader method name)
FIELD_TYPES: dict[str, tuple[str, str]] = {
    "bool": ("bool", "Bool"),
    "u8": ("byte", "U8"),
    "i16": ("short", "I16"),
    "u16": ("ushort", "U16"),
    "i32": ("int", "I32"),
    "u32": ("uint", "U32"),
    "i64": ("long", "I64"),
    "u64": ("ulong", "U64"),
    "f32": ("float", "F32"),
    "f64": ("double", "F64"),
    "text": ("string", "Text"),
    "vec3": ("Vector4", "Vec3"),
    "vec4": ("Vector4", "Vec4"),
    "quat3": ("Quaternion", "Quat3"),
    "quat4": ("Quaternion", "Quat4"),
}

# table type -> (C# type, Wire method name, smallest value, largest value)
NUMBER_TYPES: dict[str, tuple[str, str, int, int]] = {
    "u8": ("byte", "U8", 0, 255),
    "i16": ("short", "I16", -32768, 32767),
    "u16": ("ushort", "U16", 0, 65535),
    "i32": ("int", "I32", -2147483648, 2147483647),
}

VECTOR_TYPES = frozenset({"vec3", "vec4", "quat3", "quat4"})

RESERVED_FIELD_NAMES = frozenset(
    {"FamilyNumber", "PacketNumber", "WriteTo", "TryRead"}
)

# Every C# keyword, reserved or contextual.  Table names always begin with an
# upper case letter and no C# keyword does, so only the lower case local names
# built for TryRead can ever collide with one.
CSHARP_KEYWORDS = frozenset(
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch",
        "char", "checked", "class", "const", "continue", "decimal", "default",
        "delegate", "do", "double", "else", "enum", "event", "explicit",
        "extern", "false", "finally", "fixed", "float", "for", "foreach",
        "goto", "if", "implicit", "in", "int", "interface", "internal", "is",
        "lock", "long", "namespace", "new", "null", "object", "operator",
        "out", "override", "params", "private", "protected", "public",
        "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof",
        "stackalloc", "static", "string", "struct", "switch", "this", "throw",
        "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe",
        "ushort", "using", "virtual", "void", "volatile", "while",
        "add", "alias", "and", "ascending", "async", "await", "by",
        "descending", "dynamic", "equals", "from", "get", "global", "group",
        "init", "into", "join", "let", "nameof", "not", "on", "orderby",
        "partial", "record", "remove", "required", "scoped", "select", "set",
        "unmanaged", "value", "var", "when", "where", "with", "yield",
    }
)

INTERFACES = """\
public interface IServerPacket
{
    void WriteTo(WireWriter writer);
}

public interface IClientPacket<TSelf> where TSelf : class, IClientPacket<TSelf>
{
    static abstract bool TryRead(ReadOnlySpan<byte> data, [NotNullWhen(true)] out TSelf? packet);
}
"""

REJECT_BLOCK = [
    "        {",
    "            packet = null;",
    "            return false;",
    "        }",
]


class Family(NamedTuple):
    name: str
    number_type: str
    number: int
    packet_type: str


class Field(NamedTuple):
    name: str
    type: str


class Packet(NamedTuple):
    direction: str
    name: str
    class_name: str
    number_type: str
    number: int
    family: Family | None
    fields: list[Field]


def fail(line_number: int, message: str) -> NoReturn:
    print(f"line {line_number}: {message}", file=sys.stderr)
    raise SystemExit(1)


def checked_name(line_number: int, word: str) -> str:
    if NAME_PATTERN.fullmatch(word) is None:
        fail(line_number, f"'{word}' is not a valid name")
    return word


def checked_field_type(line_number: int, word: str) -> str:
    if word not in FIELD_TYPES:
        fail(line_number, f"unknown type '{word}'")
    return word


def checked_number_type(line_number: int, word: str) -> str:
    if word not in NUMBER_TYPES:
        fail(line_number, f"unknown number type '{word}'")
    return word


def checked_number(line_number: int, word: str, type_name: str) -> int:
    if NUMBER_PATTERN.fullmatch(word) is None:
        fail(line_number, f"'{word}' is not a number")
    value = int(word)
    _, _, low, high = NUMBER_TYPES[type_name]
    if not low <= value <= high:
        fail(line_number, f"{value} is out of range for {type_name}")
    return value


def parse_table(text: str) -> list[Packet]:
    packets: list[Packet] = []
    class_names: set[str] = set()
    used_numbers: set[tuple[str, int | None, int]] = set()
    family: Family | None = None
    started = False
    current: Packet | None = None

    for line_number, raw in enumerate(text.splitlines(), start=1):
        line = raw.split("#", 1)[0].strip()
        if not line:
            continue
        words = line.split()
        keyword = words[0]

        if keyword == "family":
            if len(words) != 5:
                fail(line_number, "expected 'family <Name> <type> <number> <type>'")
            name = checked_name(line_number, words[1])
            number_type = checked_number_type(line_number, words[2])
            number = checked_number(line_number, words[3], number_type)
            packet_type = checked_number_type(line_number, words[4])
            family = Family(name, number_type, number, packet_type)
            started = True
            current = None
        elif keyword == "alone":
            if len(words) != 1:
                fail(line_number, "expected 'alone'")
            family = None
            started = True
            current = None
        elif keyword in ("out", "in"):
            if not started:
                fail(line_number, "packet before any 'family' or 'alone'")
            if family is None:
                if len(words) != 4:
                    fail(line_number, f"expected '{keyword} <Name> <type> <number>'")
                number_type = checked_number_type(line_number, words[2])
                number = checked_number(line_number, words[3], number_type)
            else:
                if len(words) != 3:
                    fail(line_number, f"expected '{keyword} <Name> <number>'")
                number_type = family.packet_type
                number = checked_number(line_number, words[2], number_type)
            name = checked_name(line_number, words[1])
            class_name = name if family is None else family.name + name
            if class_name in class_names:
                fail(line_number, f"duplicate packet class '{class_name}'")
            key = (keyword, None if family is None else family.number, number)
            if key in used_numbers:
                fail(line_number, f"another '{keyword}' packet already uses these numbers")
            class_names.add(class_name)
            used_numbers.add(key)
            current = Packet(keyword, name, class_name, number_type, number, family, [])
            packets.append(current)
        else:
            if current is None:
                fail(line_number, "field before any packet")
            if len(words) != 2:
                fail(line_number, "expected '<Name> <type>'")
            name = checked_name(line_number, words[0])
            field_type = checked_field_type(line_number, words[1])
            if name in RESERVED_FIELD_NAMES:
                fail(line_number, f"field name '{name}' is reserved")
            if name == current.class_name:
                fail(line_number, f"field '{name}' has the same name as its class")
            if any(existing.name == name for existing in current.fields):
                fail(line_number, f"duplicate field '{name}' in packet '{current.class_name}'")
            current.fields.append(Field(name, field_type))

    return packets


def using_lines(packets: list[Packet]) -> list[str]:
    lines = ["using System;", "using System.Diagnostics.CodeAnalysis;"]
    if any(field.type in VECTOR_TYPES for packet in packets for field in packet.fields):
        lines.append("using System.Numerics;")
    lines.append("using Evergrove.Wire;")
    return lines


def render_write(packet: Packet) -> list[str]:
    lines = ["    public void WriteTo(WireWriter writer)", "    {"]
    if packet.family is not None:
        method = NUMBER_TYPES[packet.family.number_type][1]
        lines.append(f"        writer.{method}(FamilyNumber);")
    lines.append(f"        writer.{NUMBER_TYPES[packet.number_type][1]}(PacketNumber);")
    for field in packet.fields:
        lines.append(f"        writer.{FIELD_TYPES[field.type][1]}({field.name});")
    lines.append("    }")
    return lines


def unique_local(field_name: str, taken: set[str]) -> str:
    name = field_name[0].lower() + field_name[1:]
    while name in taken or name in CSHARP_KEYWORDS:
        name += "_"
    taken.add(name)
    return name


def render_read(packet: Packet) -> list[str]:
    lines = [
        "    public static bool TryRead(ReadOnlySpan<byte> data, "
        f"[NotNullWhen(true)] out {packet.class_name}? packet)",
        "    {",
        "        var reader = new WireReader(data);",
    ]
    taken = {"reader", "packet", "data", "familyNumber", "packetNumber"}
    if packet.family is not None:
        cs_type, method, _, _ = NUMBER_TYPES[packet.family.number_type]
        lines.append(
            f"        if (!reader.{method}(out {cs_type} familyNumber) "
            "|| familyNumber != FamilyNumber)"
        )
        lines.extend(REJECT_BLOCK)
    cs_type, method, _, _ = NUMBER_TYPES[packet.number_type]
    lines.append(
        f"        if (!reader.{method}(out {cs_type} packetNumber) "
        "|| packetNumber != PacketNumber)"
    )
    lines.extend(REJECT_BLOCK)
    arguments: list[str] = []
    for field in packet.fields:
        local = unique_local(field.name, taken)
        cs_type, method = FIELD_TYPES[field.type]
        lines.append(f"        if (!reader.{method}(out {cs_type} {local}))")
        lines.extend(REJECT_BLOCK)
        arguments.append(local)
    lines.append("        if (!reader.AtEnd)")
    lines.extend(REJECT_BLOCK)
    lines.append(f"        packet = new {packet.class_name}({', '.join(arguments)});")
    lines.append("        return true;")
    lines.append("    }")
    return lines


def render_packet(packet: Packet) -> list[str]:
    parameters = ", ".join(
        f"{FIELD_TYPES[field.type][0]} {field.name}" for field in packet.fields
    )
    contract = (
        "IServerPacket"
        if packet.direction == "out"
        else f"IClientPacket<{packet.class_name}>"
    )
    signature = f"public sealed record {packet.class_name}"
    if parameters:
        signature += f"({parameters})"
    signature += f" : {contract}"

    lines = [signature, "{"]
    if packet.family is not None:
        family_type = NUMBER_TYPES[packet.family.number_type][0]
        lines.append(f"    public const {family_type} FamilyNumber = {packet.family.number};")
        lines.append("")
    packet_type = NUMBER_TYPES[packet.number_type][0]
    lines.append(f"    public const {packet_type} PacketNumber = {packet.number};")
    lines.append("")
    if packet.direction == "out":
        lines.extend(render_write(packet))
    else:
        lines.extend(render_read(packet))
    lines.append("}")
    return lines


def render(packets: list[Packet]) -> str:
    chunks = ["// <auto-generated/>", "#nullable enable", ""]
    chunks.extend(using_lines(packets))
    chunks.append("")
    chunks.append(f"namespace {NAMESPACE};")
    chunks.append("")
    chunks.extend(INTERFACES.splitlines())
    for packet in packets:
        chunks.append("")
        chunks.extend(render_packet(packet))
    return "\n".join(chunks) + "\n"


def main(argv: list[str]) -> int:
    if len(argv) != 3:
        print("usage: packetgen.py <table> <output.cs>", file=sys.stderr)
        return 2
    try:
        with open(argv[1], encoding="utf-8-sig") as table_file:
            table = table_file.read()
    except OSError as error:
        print(f"packetgen.py: {error}", file=sys.stderr)
        return 1
    packets = parse_table(table)
    try:
        with open(argv[2], "w", encoding="utf-8", newline="\n") as output_file:
            output_file.write(render(packets))
    except OSError as error:
        print(f"packetgen.py: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
