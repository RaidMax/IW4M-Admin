"""Makes the scripts of the games that have another way to write them, or lack functions of the others, from those that all
share: T7 (Black Ops III), IW2 (Call of Duty 2) and IW1 (Call of Duty and United Offensive).

Run it after any change to those. The four in T7 also have to be compiled, which only Windows can, with BO3's mod tools:
    python make_scripts.py
    build-t7.ps1 -Source ../T7/_integration_t7.gsc -OutFile ../T7/_integration_t7.compiled.gsc
"""
import os
import re

here = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))  # GameInterface
PARTS = [("base", "Shared/_integration_base.gsc"), ("shared", "Shared/_integration_shared.gsc"), ("commands", "Shared/_integration_commands.gsc")]
ZOMBIES = ("zombies", "Shared/_integration_commands_zm.gsc")
FUNCTION = re.compile(r"(?m)^([A-Za-z_]\w*)\(([^()\n]*)\)[ \t]*\n\{")
WORDS = re.compile(r'"(?:[^"\\]|\\.)*"|//[^\n]*|/\*.*?\*/|[^"/]+|/', re.S)

BUS = """// Made by make_scripts.py. Only for servers behind a Plulocity proxy, others cannot load it
#using scripts\\shared\\callbacks_shared;

#namespace integration_bus;

function autoexec start()
{
    callback::on_start_gametype( &bus_Init );
}

"""

HEAD = """// Made by make_scripts.py from the scripts that all games share. Change those instead
#using scripts\\shared\\callbacks_shared;

#namespace integration;

function autoexec start()
{
    callback::on_start_gametype( &init_all );
}

function init_all()
{
%s}

"""


def read(path):
    with open(os.path.join(here, path), encoding="utf-8", newline="") as f:
        return f.read().replace("\r\n", "\n")


def write(name, text):
    with open(os.path.join(here, name), "w", encoding="utf-8", newline="\r\n") as f:
        f.write(text.rstrip("\n") + "\n")


def convert(prefix, text, new_syntax, renamed):
    """Everything goes into one file, so functions get the name of the file they came from"""
    own = {name.lower() for name, _ in FUNCTION.findall(text)}
    pointer = "&" if new_syntax else "::"
    text = FUNCTION.sub(lambda m: f"{'function ' if new_syntax else ''}{prefix}_{m[1]}({m[2]})\n{{", text)
    text = re.sub(r"(?m)^#(?:include|inline)[^\n]*\n", "", text)

    def other(m, part):
        return ("" if part[m.end():].lstrip()[:1] == "(" else pointer) + f"{m[1]}_{m[2]}"

    def code(part):
        if part[0] == '"' or part[:2] in ("//", "/*"):
            return part
        part = re.sub(r"(?<![\w\\])::(\w+)", lambda m: f"\0{prefix}_{m[1]}", part)
        part = re.sub(r"scripts\\_integration_(\w+)::(\w+)", lambda m: other(m, part), part)
        part = re.sub(r"(?<![\w.&:\\\0])([A-Za-z_]\w*)(?=\s*\()", lambda m: f"{prefix}_{m[1]}" if m[1].lower() in own else renamed.get(m[1].lower(), m[1]), part)
        return part.replace("\0", pointer)

    return "".join(code(p) for p in WORDS.findall(text))


def body(text, name, new):
    """Another body for a function"""
    changed, n = re.subn(r"(?ms)^(" + name + r"\([^)\n]*\)\n\{\n).*?^\}", lambda m: m[1] + new + "}", text)
    assert n == 1, name
    return changed


T7 = {"getdvar": "GetDvarString"}
# Names of the oldest games. What they do not have is at the end of IW1's own part
CVARS = {"getdvar": "getCvar", "getdvarint": "getCvarInt", "setdvar": "setCvar", "setclientdvar": "setClientCvar", "println": "print",
         "disableweapons": "disableWeapon", "enableweapons": "enableWeapon", "fragbuttonpressed": "useButtonPressed", "getarraykeys": "game_KeysOf",
         "abs": "game_Positive"}
IW1 = CVARS | {"int": "(int)", "strtok": "game_Split", "getsubstr": "game_Part", "isstring": "game_IsText", "issubstr": "game_Contains"}
OLD_HEAD = """// Made by make_scripts.py from the scripts that all games share. Change those instead

init()
{
%s}

"""


def put_together(parts, head, new_syntax, renamed):
    names = [prefix for prefix, _ in parts]
    return head % "".join(f"    {n}_Init();\n" for n in names) + "\n\n".join(convert(p, read(f), new_syntax, renamed).strip("\n") for p, f in parts)


def old(folder, renamed):
    """Neither has anything to make a player faster, or to throw them, for which a blow has to do"""
    text = put_together(PARTS + [("game", f"{folder}/_integration_{folder.lower()}_game.gsc")], OLD_HEAD, False, renamed)
    text, n = re.subn(r'(?m)^    commands_AddDefaultCommand\( "SetSpeed"[^\n]*\n', "", text)
    assert n == 1
    text = re.sub(r"(?ms)^commands_(?:SetSpeedImpl|KeepSpeed)\([^)\n]*\)\n\{.*?^\}\n\n", "", text)
    text = re.sub(r"self SetVelocity\([^;]*;", "self game_Throw();", text)

    if folder == "IW1":
        # It does not tell where a player looks, only which way they face
        text = body(text, "commands_FlyWithCarrier", """    carrier endon( "stop_flying" );

    for ( ;; )
    {
        forward = anglesToForward( self.angles );
        move = ( 0, 0, 0 );

        if ( self attackButtonPressed() )
        {
            move = ( forward[0] * 60, forward[1] * 60, 0 );
        }

        if ( self meleeButtonPressed() )
        {
            move = move + ( 0, 0, 40 );
        }
        else if ( self useButtonPressed() )
        {
            move = move - ( 0, 0, 40 );
        }

        if ( move != ( 0, 0, 0 ) )
        {
            carrier moveTo( carrier.origin + move, 0.1 );
        }

        wait ( 0.05 );
    }
""")
        text = text.replace("Hold ^3fire^7 to fly, ^3melee^7 as well to go faster, or ^3grenade^7 to go back",
                            "Hold ^3fire^7 to fly, ^3melee^7 to go up, or ^3use^7 to go down")
        text = text.replace("    waittillframeend;\n", "")
    else:
        text = text.replace("or ^3grenade^7 to go back", "or ^3use^7 to go back")

    write(f"{folder}/_integration_{folder.lower()}.gsc", text)


def main():
    write("T7/_integration_t7.gsc", body(put_together(PARTS + [ZOMBIES, ("game", "T7/_integration_t7_game.gsc")], HEAD, True, T7).replace(
        "function commands__SetThirdPerson", "commands__SetThirdPerson"), "commands__SetThirdPerson", "    // the game's own is used\n").replace("\ncommands__SetThirdPerson(", "\nfunction commands__SetThirdPerson("))
    bus = convert("bus", read("Shared/_integration_message_bus.gsc"), True, T7)
    write("T7/_integration_t7_message_bus.gsc", BUS + bus[bus.index("function"):])
    old("IW2", CVARS)
    old("IW1", IW1)


if __name__ == "__main__":
    main()
