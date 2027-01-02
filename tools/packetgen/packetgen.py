"""Generate a C# file with one packet class per table entry.

Usage:
    python packetgen.py <table> <output.cs>
"""

import re
import sys
from typing import NamedTuple, NoReturn

NAME_PATTERN = re.compile(r"[A-Z][A-Za-z0-9]*")
NUMBER_PATTERN = re.compile(r"[+-]?[0-9]+")
LIMIT_PATTERN = re.compile(r"[0-9]+")

NAMESPACE = "Evergrove.Packets"
DEFAULT_LIST_LIMIT = 1000
MAX_LIMIT = 2147483647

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
    "blob": ("byte[]", "Blob"),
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

# table type -> (C# type, smallest value, largest value) of a 'fixed' value
FIXED_TYPES: dict[str, tuple[str, int, int]] = {
    "u8": ("byte", 0, 255),
    "i16": ("short", -32768, 32767),
    "u16": ("ushort", 0, 65535),
    "i32": ("int", -2147483648, 2147483647),
    "u32": ("uint", 0, 4294967295),
    "i64": ("long", -9223372036854775808, 9223372036854775807),
    "u64": ("ulong", 0, 18446744073709551615),
}

VECTOR_TYPES = frozenset({"vec3", "vec4", "quat3", "quat4"})

RESERVED_FIELD_NAMES = frozenset(
    {"FamilyNumber", "GroupNumber", "PacketNumber", "WriteTo", "TryRead"}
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
public partial interface IServerPacket
{
    void WriteTo(WireWriter writer);
}

public interface IClientPacket<TSelf> where TSelf : class, IClientPacket<TSelf>
{
    static abstract bool TryRead(ReadOnlySpan<byte> data, [NotNullWhen(true)] out TSelf? packet);
}
"""


class Family(NamedTuple):
    name: str
    number_type: str
    number: int
    packet_type: str
    group_type: str | None = None
    group_number: int | None = None


class Condition(NamedTuple):
    field_name: str
    sign: str
    value: int


class Field(NamedTuple):
    name: str
    type_name: str
    max_bytes: int | None
    list_limit: int | None
    condition: Condition | None = None


class Fixed(NamedTuple):
    type_name: str
    literal: str


Member = Field | Fixed


class Record(NamedTuple):
    name: str
    members: list[Member]


class Packet(NamedTuple):
    direction: str
    name: str
    class_name: str
    number_type: str
    number: int
    family: Family | None
    members: list[Member]


class Table(NamedTuple):
    records: list[Record]
    packets: list[Packet]


def fail(line_number: int, message: str) -> NoReturn:
    print(f"line {line_number}: {message}", file=sys.stderr)
    raise SystemExit(1)


def checked_name(line_number: int, word: str) -> str:
    if NAME_PATTERN.fullmatch(word) is None:
        fail(line_number, f"'{word}' is not a valid name")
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


def checked_limit(line_number: int, word: str) -> int:
    if LIMIT_PATTERN.fullmatch(word) is None:
        fail(line_number, f"'{word}' is not a number")
    value = int(word)
    if not 1 <= value <= MAX_LIMIT:
        fail(line_number, f"{value} is out of range for a limit")
    return value


def split_list(line_number: int, word: str) -> tuple[str, str | None]:
    start = word.find("[")
    if start < 0:
        return word, None
    count = word[start + 1 :]
    if not count.endswith("]") or "[" in count[:-1]:
        fail(line_number, f"'{word}' is not a valid type")
    return word[:start], count[:-1]


def checked_field_type(
    line_number: int, word: str, records: dict[str, Record], self_name: str
) -> tuple[str, int | None, int | None]:
    base, count = split_list(line_number, word)
    type_name = base
    max_bytes: int | None = None
    colon = base.find(":")
    if colon >= 0:
        type_name = base[:colon]
        if type_name not in ("text", "blob"):
            fail(line_number, f"unknown type '{base}'")
        max_bytes = checked_limit(line_number, base[colon + 1 :])
    # A record is only a known type for what comes after it, never for itself.
    known = type_name in FIELD_TYPES or (
        type_name in records and type_name != self_name
    )
    if not known:
        fail(line_number, f"unknown type '{type_name}'")
    list_limit: int | None = None
    if count is not None:
        list_limit = DEFAULT_LIST_LIMIT if count == "" else checked_limit(line_number, count)
    return type_name, max_bytes, list_limit


def checked_fixed(line_number: int, words: list[str]) -> Fixed:
    if len(words) != 3:
        fail(line_number, "expected 'fixed <type> <value>'")
    type_name, value = words[1], words[2]
    if type_name == "bool":
        if value not in ("true", "false"):
            fail(line_number, f"'{value}' is not a valid bool")
        return Fixed(type_name, value)
    if type_name not in FIXED_TYPES:
        fail(line_number, f"unknown fixed type '{type_name}'")
    _, low, high = FIXED_TYPES[type_name]
    if NUMBER_PATTERN.fullmatch(value) is None:
        fail(line_number, f"'{value}' is not a number")
    number = int(value)
    if not low <= number <= high:
        fail(line_number, f"{number} is out of range for {type_name}")
    return Fixed(type_name, str(number))


def checked_condition(
    line_number: int, words: list[str], members: list[Member]
) -> Condition:
    if len(words) != 4 or words[0] != "when":
        fail(line_number, "expected 'when <Field> = <value>'")
    field_name, sign, value_word = words[1], words[2], words[3]
    if sign not in ("=", "!="):
        fail(line_number, f"'{sign}' is not a condition sign")
    earlier: Field | None = None
    for member in members:
        if isinstance(member, Field) and member.name == field_name:
            earlier = member
    if earlier is None:
        fail(line_number, f"'{field_name}' is not an earlier field of this packet")
    if (
        earlier.condition is not None
        or earlier.list_limit is not None
        or earlier.type_name not in FIXED_TYPES
    ):
        fail(
            line_number,
            f"'{field_name}' cannot be the field of a 'when' condition",
        )
    if NUMBER_PATTERN.fullmatch(value_word) is None:
        fail(line_number, f"'{value_word}' is not a number")
    value = int(value_word)
    _, low, high = FIXED_TYPES[earlier.type_name]
    if not low <= value <= high:
        fail(line_number, f"{value} is out of range for {earlier.type_name}")
    return Condition(field_name, sign, value)


def parse_table(text: str) -> Table:
    records: list[Record] = []
    packets: list[Packet] = []
    record_types: dict[str, Record] = {}
    class_names: set[str] = set()
    used_numbers: set[tuple[str, int | None, int]] = set()
    family: Family | None = None
    started = False
    current: Packet | None = None
    current_record: Record | None = None

    for line_number, raw in enumerate(text.splitlines(), start=1):
        line = raw.split("#", 1)[0].strip()
        if not line:
            continue
        words = line.split()
        keyword = words[0]

        if keyword == "record":
            if len(words) != 2:
                fail(line_number, "expected 'record <Name>'")
            name = checked_name(line_number, words[1])
            if name in class_names:
                fail(line_number, f"duplicate class '{name}'")
            class_names.add(name)
            current_record = Record(name, [])
            records.append(current_record)
            record_types[name] = current_record
        elif keyword == "family":
            if len(words) not in (5, 7):
                fail(
                    line_number,
                    "expected 'family <Name> <type> <number> <type>' or "
                    "'family <Name> <type> <number> <group type> "
                    "<group number> <type>'",
                )
            name = checked_name(line_number, words[1])
            number_type = checked_number_type(line_number, words[2])
            number = checked_number(line_number, words[3], number_type)
            group_type: str | None = None
            group_number: int | None = None
            if len(words) == 7:
                group_type = checked_number_type(line_number, words[4])
                group_number = checked_number(line_number, words[5], group_type)
                packet_type = checked_number_type(line_number, words[6])
            else:
                packet_type = checked_number_type(line_number, words[4])
            family = Family(
                name, number_type, number, packet_type, group_type, group_number
            )
            started = True
            current = None
            current_record = None
        elif keyword == "alone":
            if len(words) != 1:
                fail(line_number, "expected 'alone'")
            family = None
            started = True
            current = None
            current_record = None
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
                fail(line_number, f"duplicate class '{class_name}'")
            key = (
                keyword,
                None if family is None else family.number,
                None if family is None else family.group_number,
                number,
            )
            if key in used_numbers:
                fail(line_number, f"another '{keyword}' packet already uses these numbers")
            class_names.add(class_name)
            used_numbers.add(key)
            current = Packet(keyword, name, class_name, number_type, number, family, [])
            packets.append(current)
            current_record = None
        elif keyword == "fixed":
            if current_record is not None:
                members = current_record.members
            elif current is not None:
                members = current.members
            else:
                fail(line_number, "field before any packet")
            members.append(checked_fixed(line_number, words))
        else:
            if current_record is not None:
                members = current_record.members
                class_name = current_record.name
            elif current is not None:
                members = current.members
                class_name = current.class_name
            else:
                fail(line_number, "field before any packet")
            if len(words) not in (2, 6):
                fail(line_number, "expected '<Name> <type>'")
            name = checked_name(line_number, words[0])
            type_name, max_bytes, list_limit = checked_field_type(
                line_number, words[1], record_types, class_name
            )
            if name in RESERVED_FIELD_NAMES:
                fail(line_number, f"field name '{name}' is reserved")
            if name == class_name:
                fail(line_number, f"field '{name}' has the same name as its class")
            if any(
                isinstance(existing, Field) and existing.name == name
                for existing in members
            ):
                fail(line_number, f"duplicate field '{name}' in '{class_name}'")
            condition: Condition | None = None
            if len(words) == 6:
                if (
                    current_record is not None
                    or current is None
                    or current.direction != "in"
                ):
                    fail(
                        line_number,
                        "'when' is only allowed on a field of an 'in' packet",
                    )
                if (
                    list_limit is not None
                    or type_name not in FIELD_TYPES
                    or type_name == "blob"
                ):
                    fail(
                        line_number,
                        "a field with 'when' must be a built-in type",
                    )
                condition = checked_condition(line_number, words[2:], members)
            members.append(
                Field(name, type_name, max_bytes, list_limit, condition)
            )

    return Table(records, packets)


def all_fields(records: list[Record], packets: list[Packet]) -> list[Field]:
    fields: list[Field] = []
    for record in records:
        fields.extend(member for member in record.members if isinstance(member, Field))
    for packet in packets:
        fields.extend(member for member in packet.members if isinstance(member, Field))
    return fields


def using_lines(records: list[Record], packets: list[Packet]) -> list[str]:
    fields = all_fields(records, packets)
    lines = ["using System;"]
    if any(field.list_limit is not None for field in fields):
        lines.append("using System.Collections.Generic;")
    lines.append("using System.Diagnostics.CodeAnalysis;")
    if any(field.type_name in VECTOR_TYPES for field in fields):
        lines.append("using System.Numerics;")
    lines.append("using Evergrove.Wire;")
    return lines


def element_cs_type(field: Field) -> str:
    if field.type_name in FIELD_TYPES:
        return FIELD_TYPES[field.type_name][0]
    return field.type_name


def field_cs_type(field: Field) -> str:
    if field.list_limit is not None:
        return f"IReadOnlyList<{element_cs_type(field)}>"
    return element_cs_type(field)


def property_cs_type(field: Field) -> str:
    # A field that is only in the packet for some values of another one is
    # null when it was not there.
    if field.condition is not None:
        return f"{field_cs_type(field)}?"
    return field_cs_type(field)


def size_argument(max_bytes: int | None) -> str:
    return "" if max_bytes is None else f", {max_bytes}"


def write_size_argument(field: Field) -> str:
    # WireWriter.Blob takes no limit; only the reader limits a blob.
    if field.type_name == "blob":
        return ""
    return size_argument(field.max_bytes)


def reject_block(assignment: str) -> list[str]:
    return [
        "        {",
        f"            {assignment};",
        "            return false;",
        "        }",
    ]


def unique_name(base: str, taken: set[str]) -> str:
    name = base
    while name in taken or name in CSHARP_KEYWORDS:
        name += "_"
    taken.add(name)
    return name


def unique_local(field_name: str, taken: set[str]) -> str:
    return unique_name(field_name[0].lower() + field_name[1:], taken)


def write_member_lines(member: Member, taken: set[str]) -> list[str]:
    if isinstance(member, Fixed):
        method = FIELD_TYPES[member.type_name][1]
        return [f"        writer.{method}({member.literal});"]
    field = member
    if field.list_limit is not None:
        item_writer = unique_name("listWriter", taken)
        item = unique_name("listItem", taken)
        if field.type_name in FIELD_TYPES:
            method = FIELD_TYPES[field.type_name][1]
            body = f"{item_writer}.{method}({item}{write_size_argument(field)})"
        else:
            body = f"{item}.WriteTo({item_writer})"
        return [f"        writer.List({field.name}, ({item_writer}, {item}) => {body});"]
    if field.type_name in FIELD_TYPES:
        method = FIELD_TYPES[field.type_name][1]
        return [
            f"        writer.{method}({field.name}{write_size_argument(field)});"
        ]
    return [f"        {field.name}.WriteTo(writer);"]


def conditional_read_lines(
    field: Field,
    condition: Condition,
    taken: set[str],
    reject: list[str],
    seen: dict[str, str],
) -> tuple[list[str], str]:
    local = unique_local(field.name, taken)
    seen[field.name] = local
    control = seen[condition.field_name]
    cs_type, method = FIELD_TYPES[field.type_name]
    value = unique_name(local + "Value", taken)
    sign = "==" if condition.sign == "=" else "!="
    inner_reject = [f"    {line}" for line in reject]
    lines = [
        f"        {element_cs_type(field)}? {local} = null;",
        f"        if ({control} {sign} {condition.value})",
        "        {",
        f"            if (!reader.{method}(out {cs_type} {value}"
        f"{size_argument(field.max_bytes)}))",
        *inner_reject,
        f"            {local} = {value};",
        "        }",
    ]
    return lines, local


def read_member_lines(
    member: Member,
    taken: set[str],
    reject: list[str],
    seen: dict[str, str],
) -> tuple[list[str], str | None]:
    if isinstance(member, Fixed):
        method = FIELD_TYPES[member.type_name][1]
        return [f"        if (!reader.{method}(out _))", *reject], None
    field = member
    if field.condition is not None:
        return conditional_read_lines(field, field.condition, taken, reject, seen)
    local = unique_local(field.name, taken)
    seen[field.name] = local
    if field.list_limit is not None:
        item_reader = unique_name("listReader", taken)
        item = unique_name("listItem", taken)
        element_type = element_cs_type(field)
        if field.type_name == "blob":
            span = unique_name(local + "Span", taken)
            lines = [
                f"        if (!reader.List((ref WireReader {item_reader}, "
                f"out {element_type} {item}) =>",
                "                {",
                f"                    if (!{item_reader}.Blob("
                f"out ReadOnlySpan<byte> {span}{size_argument(field.max_bytes)}))",
                "                    {",
                f"                        {item} = Array.Empty<byte>();",
                "                        return false;",
                "                    }",
                f"                    {item} = {span}.ToArray();",
                "                    return true;",
                f"                }}, {field.list_limit}, "
                f"out List<{element_type}> {local}))",
                *reject,
            ]
            return lines, local
        if field.type_name in FIELD_TYPES:
            method = FIELD_TYPES[field.type_name][1]
            call = (
                f"{item_reader}.{method}(out {item}"
                f"{size_argument(field.max_bytes)})"
            )
        else:
            call = f"{field.type_name}.TryRead(ref {item_reader}, out {item})"
        lines = [
            f"        if (!reader.List((ref WireReader {item_reader}, "
            f"out {element_type} {item}) => {call}, {field.list_limit}, "
            f"out List<{element_type}> {local}))",
            *reject,
        ]
        return lines, local
    if field.type_name == "blob":
        span = unique_name(local + "Span", taken)
        lines = [
            f"        if (!reader.Blob(out ReadOnlySpan<byte> {span}"
            f"{size_argument(field.max_bytes)}))",
            *reject,
            f"        byte[] {local} = {span}.ToArray();",
        ]
        return lines, local
    if field.type_name in FIELD_TYPES:
        cs_type, method = FIELD_TYPES[field.type_name]
        return (
            [
                f"        if (!reader.{method}(out {cs_type} {local}"
                f"{size_argument(field.max_bytes)}))",
                *reject,
            ],
            local,
        )
    return (
        [
            f"        if (!{field.type_name}.TryRead(ref reader, "
            f"out {field.type_name} {local}))",
            *reject,
        ],
        local,
    )


def render_write(members: list[Member], header: list[str]) -> list[str]:
    taken = {"writer"}
    lines = ["    public void WriteTo(WireWriter writer)", "    {", *header]
    for member in members:
        lines.extend(write_member_lines(member, taken))
    lines.append("    }")
    return lines


def render_packet_write(packet: Packet) -> list[str]:
    header: list[str] = []
    if packet.family is not None:
        method = NUMBER_TYPES[packet.family.number_type][1]
        header.append(f"        writer.{method}(FamilyNumber);")
        if packet.family.group_type is not None and packet.family.group_number is not None:
            group_method = NUMBER_TYPES[packet.family.group_type][1]
            header.append(f"        writer.{group_method}(GroupNumber);")
    header.append(f"        writer.{NUMBER_TYPES[packet.number_type][1]}(PacketNumber);")
    return render_write(packet.members, header)


def render_record_write(record: Record) -> list[str]:
    return render_write(record.members, [])


def render_packet_read(packet: Packet) -> list[str]:
    lines = [
        "    public static bool TryRead(ReadOnlySpan<byte> data, "
        f"[NotNullWhen(true)] out {packet.class_name}? packet)",
        "    {",
        "        var reader = new WireReader(data);",
    ]
    taken = {"reader", "packet", "data", "familyNumber", "packetNumber"}
    if packet.family is not None and packet.family.group_number is not None:
        taken.add("groupNumber")
    reject = reject_block("packet = null")
    if packet.family is not None:
        cs_type, method, _, _ = NUMBER_TYPES[packet.family.number_type]
        lines.append(
            f"        if (!reader.{method}(out {cs_type} familyNumber) "
            "|| familyNumber != FamilyNumber)"
        )
        lines.extend(reject)
        if packet.family.group_type is not None and packet.family.group_number is not None:
            group_type, group_method, _, _ = NUMBER_TYPES[packet.family.group_type]
            lines.append(
                f"        if (!reader.{group_method}(out {group_type} groupNumber) "
                "|| groupNumber != GroupNumber)"
            )
            lines.extend(reject)
    cs_type, method, _, _ = NUMBER_TYPES[packet.number_type]
    lines.append(
        f"        if (!reader.{method}(out {cs_type} packetNumber) "
        "|| packetNumber != PacketNumber)"
    )
    lines.extend(reject)
    arguments: list[str] = []
    seen: dict[str, str] = {}
    for member in packet.members:
        member_lines, value = read_member_lines(member, taken, reject, seen)
        lines.extend(member_lines)
        if value is not None:
            arguments.append(value)
    lines.append("        if (!reader.AtEnd)")
    lines.extend(reject)
    lines.append(f"        packet = new {packet.class_name}({', '.join(arguments)});")
    lines.append("        return true;")
    lines.append("    }")
    return lines


def render_record_read(record: Record) -> list[str]:
    lines = [
        f"    public static bool TryRead(ref WireReader reader, "
        f"out {record.name} value)",
        "    {",
    ]
    taken = {"reader", "value"}
    reject = reject_block("value = null!")
    arguments: list[str] = []
    seen: dict[str, str] = {}
    for member in record.members:
        member_lines, value = read_member_lines(member, taken, reject, seen)
        lines.extend(member_lines)
        if value is not None:
            arguments.append(value)
    lines.append(f"        value = new {record.name}({', '.join(arguments)});")
    lines.append("        return true;")
    lines.append("    }")
    return lines


def render_record(record: Record) -> list[str]:
    fields = [member for member in record.members if isinstance(member, Field)]
    parameters = ", ".join(
        f"{field_cs_type(field)} {field.name}" for field in fields
    )
    signature = f"public sealed record {record.name}"
    if parameters:
        signature += f"({parameters})"
    lines = [signature, "{"]
    lines.extend(render_record_write(record))
    lines.extend(render_record_read(record))
    lines.append("}")
    return lines


def render_packet(packet: Packet) -> list[str]:
    fields = [member for member in packet.members if isinstance(member, Field)]
    parameters = ", ".join(
        f"{property_cs_type(field)} {field.name}" for field in fields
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
        if packet.family.group_type is not None and packet.family.group_number is not None:
            group_type = NUMBER_TYPES[packet.family.group_type][0]
            lines.append(
                f"    public const {group_type} GroupNumber = {packet.family.group_number};"
            )
            lines.append("")
    packet_type = NUMBER_TYPES[packet.number_type][0]
    lines.append(f"    public const {packet_type} PacketNumber = {packet.number};")
    lines.append("")
    if packet.direction == "out":
        lines.extend(render_packet_write(packet))
    else:
        lines.extend(render_packet_read(packet))
    lines.append("}")
    return lines


def render(table: Table) -> str:
    chunks = ["// <auto-generated/>", "#nullable enable", ""]
    chunks.extend(using_lines(table.records, table.packets))
    chunks.append("")
    chunks.append(f"namespace {NAMESPACE};")
    chunks.append("")
    chunks.extend(INTERFACES.splitlines())
    for record in table.records:
        chunks.append("")
        chunks.extend(render_record(record))
    for packet in table.packets:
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
    parsed = parse_table(table)
    try:
        with open(argv[2], "w", encoding="utf-8", newline="\n") as output_file:
            output_file.write(render(parsed))
    except OSError as error:
        print(f"packetgen.py: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
