"""Save a YMM4 project copy with the renamed color effect types."""

import argparse
import codecs
import json
from pathlib import Path
import re

OLD_ASSEMBLY = "YMM4ColorManagement.VideoEffect.ColorSpaceTransform"
NEW_ASSEMBLY = "YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform"
EFFECT_TYPES = {
    f"{OLD_ASSEMBLY}.{effect}": f"{NEW_ASSEMBLY}.{effect}"
    for effect in ("ColorSpaceTransformVideoEffect", "Mapping.GamutMappingVideoEffect", "Mapping.ToneMappingVideoEffect")
}

JSON_STRING = r'"(?:\\.|[^"\\])*"'
# JSONを検証したあと、文字列値の内側を読み飛ばしてプロパティの型指定だけを探す。
STRING_PROPERTY = re.compile(rf"(?P<key>{JSON_STRING})(?P<separator>\s*:\s*)(?P<value>{JSON_STRING})|{JSON_STRING}")


def migrate_project(text: str) -> tuple[str, int]:
    if not isinstance(json.loads(text), dict):
        raise ValueError("Expected a YMM4 project JSON object.")

    replaced = 0

    def rename_type(match: re.Match[str]) -> str:
        nonlocal replaced
        if match["key"] is None or json.loads(match["key"]) != "$type":
            return match[0]

        qualified_name = json.loads(match["value"])
        type_name, comma, assembly_identity = qualified_name.partition(",")
        assembly_name, suffix_comma, suffix = assembly_identity.partition(",")
        new_type = EFFECT_TYPES.get(type_name.strip())
        if not comma or assembly_name.strip() != OLD_ASSEMBLY or new_type is None:
            return match[0]

        replaced += 1
        new_identity = f"{new_type}, {NEW_ASSEMBLY}{suffix_comma}{suffix}"
        return f'{match["key"]}{match["separator"]}{json.dumps(new_identity)}'

    return STRING_PROPERTY.sub(rename_type, text), replaced


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("project", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    if any(path.suffix.lower() != ".ymmp" for path in (args.project, args.output)):
        parser.error("Both paths must end in .ymmp.")
    try:
        original = args.project.read_bytes()
        encoding = "utf-8-sig" if original.startswith(codecs.BOM_UTF8) else "utf-8"
        migrated, changed = migrate_project(original.decode(encoding))
        if changed == 0:
            print("No old color effect type names were found.")
            return
        with args.output.open("xb") as stream:
            stream.write(migrated.encode(encoding))
    except (OSError, ValueError) as error:
        parser.error(str(error))
    print(f"Renamed {changed} color effect type reference(s) in {args.output}.")


if __name__ == "__main__":
    main()
