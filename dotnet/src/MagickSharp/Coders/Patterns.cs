using System.Collections.Frozen;

namespace MagickSharp.Coders;

/// <summary>The built-in images of pattern: (coders/pattern.c), as Base64 of their PBM or GIF files.</summary>
internal static class Patterns
{
    public static byte[]? Find(string name)
        => Files.TryGetValue(name, out string? file) ? Convert.FromBase64String(file) : null;

    private static readonly FrozenDictionary<string, string> Files = new Dictionary<string, string>
    {
        ["BRICKS"] = "UDQKMTYgMTYKAAEAAQABAAEAAQABAAH//wEAAQABAAEAAQABAAEA//8=",
        ["CHECKERBOARD"] = "R0lGODdhHgAeAPABAGZmZpmZmSH5BAAAAAAALAAAAAAeAB4AAAJCjI8Jy+0JkZstWoptxFRDPnkKWIkHWZoByqgGu7grLMNATbs2zvI26iMFQU"
            + "NOMaPLqXbJXhP4FEaJU2MVuVSamKoCADs=",
        ["CIRCLES"] = "UDQKMTYgMTYKB/AYDCACQAFAAYAAgACAAIAAgACAAIAAQAFAASACGAw=",
        ["CROSSHATCH"] = "UDQKOCA0Cv8RERE=",
        ["CROSSHATCH30"] = "UDQKOCA0CoFmGGY=",
        ["CROSSHATCH45"] = "UDQKOCA4CohQIFCIBQIF",
        ["FISHSCALES"] = "UDQKMTYgOAoCQAwwcA6AAUACMAwOcAGA",
        ["GRAY0"] = "UDQKMzIgMzIK//////////////////////////////////////////////////////////////////////////////////////////////////"
            + "////////////////////////////////////////////////////////////////////////8=",
        ["GRAY5"] = "UDQKMzIgMzIK////////////////3d3d3f///////////////9/f39/////////////////d3d3d////////////////39/f3/////////////"
            + "///93d3d3////////////////f39/f////////////////3d3d3f///////////////9/f398=",
        ["GRAY10"] = "UDQKMzIgMzIK/////3d3d3f/////39/f3/////93d3d3//////3d/d3/////d3d3d//////f39/f/////3d3d3f//////f39/f////93d3d3//"
            + "///9/f39//////d3d3d//////93f3d/////3d3d3f/////39/f3/////93d3d3//////39/f0=",
        ["GRAY15"] = "UDQKMzIgMzIKd3d3d//////dXV1d/////3d3d3f/////1d3V3f////93d3d3/////91dXV3/////d3d3d//////d1d3V/////3d3d3f/////3V"
            + "1dXf////93d3d3/////9Xd1d3/////d3d3d//////dXV1d/////3d3d3f/////3dXd1f////8=",
        ["GRAY20"] = "UDQKMzIgMzIKqqqqqv////+7u7u7/////6qqqqr/////uru6u/////+qqqqq/////7u7u7v/////qqqqqv////+6urq6/////6qqqqr/////u7"
            + "u7u/////+qqqqq/////7q7urv/////qqqqqv////+7u7u7/////6qqqqr/////urq6uv////8=",
        ["GRAY25"] = "UDQKMzIgMzIK/////1VVVVX/////VVVVVf////9VVVVV/////1VVVVX/////VVVVVf////9VVVVV/////1VVVVX/////VVVVVf////9VVVVV//"
            + "///1VVVVX/////VVVVVf////9VVVVV/////1VVVVX/////VVVVVf////9VVVVV/////1VVVVU=",
        ["GRAY30"] = "UDQKMzIgMzIK/////1VVVVXu7u7uVVVVVf////9VVVVV7v7u/lVVVVX/////VVVVVe7u7u5VVVVV/////1VVVVX+/v7+VVVVVf////9VVVVV7u"
            + "7u7lVVVVX/////VVVVVe7+7v5VVVVV/////1VVVVXu7u7uVVVVVf////9VVVVV/v7+/lVVVVU=",
        ["GRAY35"] = "UDQKMzIgMzIKqqqqqt3d3d2qqqqqf39/f6qqqqrd3d3dqqqqqnf3d/eqqqqq3d3d3aqqqqp/f39/qqqqqt3d3d2qqqqq9/f396qqqqrd3d3dqq"
            + "qqqn9/f3+qqqqq3d3d3aqqqqp393f3qqqqqt3d3d2qqqqqf39/f6qqqqrd3d3dqqqqqvf39/c=",
        ["GRAY40"] = "UDQKMzIgMzIK7u7u7lVVVVWrq6urVVVVVe7u7u5VVVVVu7q7ulVVVVXu7u7uVVVVVaurq6tVVVVV7u7u7lVVVVW6u7q7VVVVVe7u7u5VVVVVq6"
            + "urq1VVVVXu7u7uVVVVVbu6u7pVVVVV7u7u7lVVVVWrq6urVVVVVe7u7u5VVVVVuru6u1VVVVU=",
        ["GRAY45"] = "UDQKMzIgMzIKu7u7u1VVVVWqqqqqVVVVVaurq6tVVVVVqqqqqlVVVVW7u7u7VVVVVaqqqqpVVVVVu6u7q1VVVVWqqqqqVVVVVbu7u7tVVVVVqq"
            + "qqqlVVVVWrq6urVVVVVaqqqqpVVVVVu7u7u1VVVVWqqqqqVVVVVburu6tVVVVVqqqqqlVVVVU=",
        ["GRAY50"] = "UDQKMzIgMzIKqqqqqlVVVVWqqqqqVVVVVaqqqqpVVVVVqqqqqlVVVVWqqqqqVVVVVaqqqqpVVVVVqqqqqlVVVVWqqqqqVVVVVaqqqqpVVVVVqq"
            + "qqqlVVVVWqqqqqVVVVVaqqqqpVVVVVqqqqqlVVVVWqqqqqVVVVVaqqqqpVVVVVqqqqqlVVVVU=",
        ["GRAY55"] = "UDQKMzIgMzIKVVVVVaqqqqpVVVVVKioqKlVVVVWqqqqqVVVVVSIiIiJVVVVVqqqqqlVVVVUiKiIqVVVVVaqqqqpVVVVVIiIiIlVVVVWqqqqqVV"
            + "VVVSoqKipVVVVVqqqqqlVVVVUiIiIiVVVVVaqqqqpVVVVVIioiKlVVVVWqqqqqVVVVVSIiIiI=",
        ["GRAY60"] = "UDQKMzIgMzIKEREREaqqqqpERURFqqqqqhERERGqqqqqVFRUVKqqqqoRERERqqqqqkVERUSqqqqqEREREaqqqqpUVFRUqqqqqhERERGqqqqqRE"
            + "VERaqqqqoRERERqqqqqlRUVFSqqqqqEREREaqqqqpFREVEqqqqqhERERGqqqqqVFRUVKqqqqo=",
        ["GRAY65"] = "UDQKMzIgMzIKRERERKqqqqoBAQEBqqqqqkRERESqqqqqERAREKqqqqpEREREqqqqqgEBAQGqqqqqRERERKqqqqoQEBAQqqqqqkRERESqqqqqAQ"
            + "EBAaqqqqpEREREqqqqqhEQERCqqqqqRERERKqqqqoBAQEBqqqqqkRERESqqqqqEBAQEKqqqqo=",
        ["GRAY70"] = "UDQKMzIgMzIKqqqqqgAAAACqqqqqEREREaqqqqoAAAAAqqqqqgEBAQGqqqqqAAAAAKqqqqoRERERqqqqqgAAAACqqqqqEQERAaqqqqoAAAAAqq"
            + "qqqhERERGqqqqqAAAAAKqqqqoBAQEBqqqqqgAAAACqqqqqEREREaqqqqoAAAAAqqqqqhEBEQE=",
        ["GRAY75"] = "UDQKMzIgMzIKqqqqqgAAAACqqqqqAAAAAKqqqqoAAAAAqqqqqgAAAACqqqqqAAAAAKqqqqoAAAAAqqqqqgAAAACqqqqqAAAAAKqqqqoAAAAAqq"
            + "qqqgAAAACqqqqqAAAAAKqqqqoAAAAAqqqqqgAAAACqqqqqAAAAAKqqqqoAAAAAqqqqqgAAAAA=",
        ["GRAY80"] = "UDQKMzIgMzIKAAAAAFVVVVUAAAAAURFREQAAAABVVVVVAAAAABEREREAAAAAVVVVVQAAAABRUVFRAAAAAFVVVVUAAAAAEREREQAAAABVVVVVAA"
            + "AAAFERUREAAAAAVVVVVQAAAAARERERAAAAAFVVVVUAAAAAUVFRUQAAAABVVVVVAAAAABERERE=",
        ["GRAY85"] = "UDQKMzIgMzIKAAAAAIiKiIoAAAAAIiIiIgAAAACoqKioAAAAACIiIiIAAAAAioiKiAAAAAAiIiIiAAAAAKioqKgAAAAAIiIiIgAAAACIioiKAA"
            + "AAACIiIiIAAAAAqKioqAAAAAAiIiIiAAAAAIqIiogAAAAAIiIiIgAAAACoqKioAAAAACIiIiI=",
        ["GRAY90"] = "UDQKMzIgMzIKCAgICAAAAAAiIiIiAAAAAICIgIgAAAAAIiIiIgAAAAAICAgIAAAAACIiIiIAAAAAgICAgAAAAAAiIiIiAAAAAAgICAgAAAAAIi"
            + "IiIgAAAACAiICIAAAAACIiIiIAAAAACAgICAAAAAAiIiIiAAAAAICAgIAAAAAAIiIiIgAAAAA=",
        ["GRAY95"] = "UDQKMzIgMzIKAAAAAAAAAAAAAAAAEREREQAAAAAAAAAAAAAAABAQEBAAAAAAAAAAAAAAAAARERERAAAAAAAAAAAAAAAAEBAQEAAAAAAAAAAAAA"
            + "AAABEREREAAAAAAAAAAAAAAAAQEBAQAAAAAAAAAAAAAAAAEREREQAAAAAAAAAAAAAAABAQEBA=",
        ["GRAY100"] = "UDQKMzIgMzIKAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
            + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
        ["HEXAGONS"] = "UDQKMzAgMTgKEAEAABABAAAgAIAAIACAAEAAQABAAEAAgAAgAIAAIAAAAB/8gAAgAIAAIABAAEAAQABAACAAgAAgAIAAEAEAABABAAAP/gAA",
        ["HORIZONTAL"] = "UDQKOCA0Cv8AAAA=",
        ["HORIZONTAL2"] = "UDQKOCA4Cv8A/wD/AP8A",
        ["HORIZONTAL3"] = "UDQKOSA5CgAAAAD/gAAAAAD/gAAAAAD/gA==",
        ["HORIZONTALSAW"] = "UDQKMTYgOAoAAAAAAAAQECgoRESCggEB",
        ["HS_BDIAGONAL"] = "UDQKOCA4CgECBAgQIECA",
        ["HS_CROSS"] = "UDQKOCA4ChAQEP8QEBAQ",
        ["HS_DIAGCROSS"] = "UDQKOCA4CoFCJBgYJEKB",
        ["HS_FDIAGONAL"] = "UDQKOCA4CoBAIBAIBAIB",
        ["HS_HORIZONTAL"] = "UDQKOCA4CgAAAP8AAAAA",
        ["HS_VERTICAL"] = "UDQKOCA4ChAQEBAQEBAQ",
        ["LEFT30"] = "UDQKOCA0CsAwDAM=",
        ["LEFT45"] = "UDQKOCA4CoBAIBAIBAIB",
        ["LEFTSHINGLE"] = "UDQKMjQgMjQKAAABAAABAAACAAACAAAEAAAEAAAI////AQAAAQAAAgAAAgAABAAABAAACAAA////AAEAAAEAAAIAAAIAAAQAAAQAAAgA////",
        ["OCTAGONS"] = "UDQKMTYgMTYKB/AICBAEIAJAAYAAgACAAIAAgACAAIAAQAEgAhAECAg=",
        ["RIGHT30"] = "UDQKOCA0CgMMMMA=",
        ["RIGHT45"] = "UDQKOCA4CgECBAgQIECA",
        ["RIGHTSHINGLE"] = "UDQKMjQgMjQKAAAIAAAIAAAEAAAEAAACAAACAAAB////AAgAAAgAAAQAAAQAAAIAAAIAAAEA////CAAACAAABAAABAAAAgAAAgAAAQAA////",
        ["SMALLFISHSCALES"] = "UDQKOCA4CoCAQTYICBRj",
        ["VERTICAL"] = "UDQKOCA4ChERERERERER",
        ["VERTICAL2"] = "UDQKOCA4Cqqqqqqqqqqq",
        ["VERTICAL3"] = "UDQKOSA5CiSAJIAkgCSAJIAkgCSAJIAkgA==",
        ["VERTICALBRICKS"] = "UDQKMTYgMTYK/wEBAQEBAQEBAQEBAQEBAQH/AQEBAQEBAQEBAQEBAQE=",
        ["VERTICALLEFTSHINGLE"] = "UDQKMjQgMjQKAQEBAQEBAQEBAQEBAQGBAQFhAQEZAQEHAQEBAQEBAQEBAQEBAYEBAWEBARkBAQcBAQEBAQEBAQEBAQEBgQEBYQEBGQEBBwEB",
        ["VERTICALRIGHTSHINGLE"] = "UDQKMjQgMjQKAQEBAQEBAQEBAQEBAQMBAQ0BATEBAcEBAQEBAQEBAQEBAQEBAQEDAQENAQExAQHBAQEBAQEBAQEBAQEBAwEBDQEBMQEBwQEB",
        ["VERTICALSAW"] = "UDQKOCAxNgpAIBAIECBAgEAgEAgQIECA",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
}
