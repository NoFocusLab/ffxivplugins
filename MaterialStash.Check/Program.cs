using System.Text.RegularExpressions;
using MaterialStash;

// 1. The rule itself. 2. Every game call in Material Stash that sells, discards or desynthesizes an item
// has a relic check (Items.IsRelic) above it in the same method. 3. What the Gear tab may touch (GearRule).

var failures = 0;
var actions = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";

void Fail(string message, string? file = null, int line = 0)
{
    failures++;
    var at = file == null ? "" : $" file={file},line={line}";
    Console.WriteLine(actions ? $"::error{at}::{message}" : $"FAIL{at}: {message}");
}

void Rule(byte rarity, uint slot, bool relic, string what)
{
    if (RelicRule.IsRelic(rarity, slot) != relic)
        Fail($"RelicRule.IsRelic({rarity}, {slot}) should be {relic} ({what}). Fix MaterialStash/RelicRule.cs.",
            "MaterialStash/RelicRule.cs", 1);
}

Rule(4, 1, true, "relic main hand");
Rule(4, 13, true, "relic weapon using both hands");
Rule(4, 3, true, "relic armour");
Rule(4, 0, false, "purple item that isn't equipment");
foreach (byte other in new byte[] { 1, 2, 3, 7 }) Rule(other, 1, false, "equipment that isn't purple");

// The Gear tab: white level 80 gear that nothing protects, then one protection at a time.
var plain = new GearFacts(Rarity: 1, EquipSlotCategory: 4, Level: 80, ItemLevel: 500, InGearset: false, KeepOnMe: false, Materia: 0);
void Gear(GearAction action, GearFacts f, bool allowed, string what)
{
    if (GearRule.Blocked(action, f, 90, 600) == null != allowed)
        Fail($"GearRule.Blocked({action}) should {(allowed ? "allow" : "stop")} {what}. Fix MaterialStash/GearRule.cs.", "MaterialStash/GearRule.cs", 1);
}
foreach (var a in new[] { GearAction.Desynth, GearAction.Sell, GearAction.Market, GearAction.Retainer, GearAction.Armoury })
{
    var destroys = a is GearAction.Desynth or GearAction.Sell or GearAction.Market;
    Gear(a, plain, true, "plain old gear");
    Gear(a, plain with { Level = 90, ItemLevel = 600 }, true, "gear right at both limits");
    Gear(a, plain with { InGearset = true }, false, "gear in a gearset");
    Gear(a, plain with { InGearset = null }, false, "anything while gearsets can't be read");
    Gear(a, plain with { Level = 1 }, false, "level 1 gear");
    Gear(a, plain with { KeepOnMe = true }, false, "a keep-on-me item");
    Gear(a, plain with { Level = 91 }, false, "gear above the level limit");
    Gear(a, plain with { ItemLevel = 601 }, false, "gear above the item level limit");
    Gear(a, plain with { EquipSlotCategory = 17 }, false, "a soul crystal");
    Gear(a, plain with { EquipSlotCategory = 0 }, false, "an item that isn't gear");
    Gear(a, plain with { Rarity = 4 }, !destroys, "a relic");
    Gear(a, plain with { Materia = 1 }, !destroys, "gear with materia still in it");
    if (GearRule.Destroys(a) != destroys) Fail($"GearRule.Destroys({a}) should be {destroys}.", "MaterialStash/GearRule.cs", 1);
    if (!GearRule.TakeMateriaOut(a, plain with { Materia = 2 })) Fail($"Materia should come out before {a}.", "MaterialStash/GearRule.cs", 1);
    if (GearRule.TakeMateriaOut(a, plain with { Materia = 2, Rarity = 4 })) Fail("Relics keep their materia.", "MaterialStash/GearRule.cs", 1);
}
if (GearRule.LeftOut(plain with { Level = 100, ItemLevel = 790 }, 0, 0) != null) Fail("A limit of 0 should mean no limit.", "MaterialStash/GearRule.cs", 1);
foreach (byte rarity in new byte[] { 1, 2, 3, 4, 7 })
    if (GearRule.CanTurnIn(rarity) != rarity is 2 or 3) Fail($"GearRule.CanTurnIn({rarity}) is wrong.", "MaterialStash/GearRule.cs", 1);

var root = Directory.GetCurrentDirectory();
while (root != null && !Directory.Exists(Path.Combine(root, "MaterialStash"))) root = Path.GetDirectoryName(root);
if (root == null) { Fail("MaterialStash folder not found. Run this from inside the repository."); return 1; }

// The calls that get rid of an item. A new way to do that belongs in this list.
var destructive = new (string What, string Text)[]
{
    ("lists an item on the market board", "MoveToRetainerMarket("),
    ("discards an item", "DiscardItem("),
    ("desynthesizes an item", "SalvageItem("),
    ("has a retainer sell an item", "\"Have Retainer Sell Items\""),
};
var seen = new HashSet<string>();
var member = new Regex(@"^    [^\s/{}\[].*\(");   // a method of the file's class starts here
var folder = Path.Combine(root, "MaterialStash");
foreach (var path in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
{
    var file = Path.GetRelativePath(root, path).Replace('\\', '/');
    if (file.Contains("/obj/") || file.Contains("/bin/")) continue;
    var guarded = false;
    var number = 0;
    foreach (var raw in File.ReadLines(path))
    {
        number++;
        var code = raw.TrimStart().StartsWith("//") ? "" : raw;
        if (member.IsMatch(code)) guarded = false;
        if (code.Contains("Items.IsRelic(")) guarded = true;
        foreach (var (what, text) in destructive)
        {
            if (!code.Contains(text)) continue;
            seen.Add(text);
            if (!guarded)
                Fail($"{file} line {number} {what} without a relic check. Add `if (Items.IsRelic(itemId))` " +
                     "above it in the same method, and skip the item when it is true.", file, number);
        }
    }
}
foreach (var (what, text) in destructive)
    if (!seen.Contains(text))
        Fail($"No line in MaterialStash contains {text} (the call that {what}), so nothing checks it. " +
             "If the call was renamed or removed, update the list in MaterialStash.Check/Program.cs.");

Console.WriteLine(failures == 0 ? "Relic and gear rules: OK." : $"Relic and gear rules: {failures} failure(s).");
return failures == 0 ? 0 : 1;
