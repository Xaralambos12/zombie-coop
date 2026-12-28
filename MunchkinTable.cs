using System.Net.WebSockets;
using System.Text.Json;
using TichuGame;   // reuses TClient (per-connection send queue)

namespace MunchkinGame;

// ===========================================================================================
//  MUNCHKIN - card game engine (server authoritative).
//  All card names, jokes and art are ORIGINAL (emoji art). Only the game MECHANICS follow the
//  well-known Munchkin rules. Layout of this file:
//    1. Card model       (MkKind, MkSlot, MkDef)
//    2. MkCards          (all card data: shared base cards + one extra set per edition)
//    3. Game helper types (MkPlayer, MkCombat, MkPend)
//    4. MunchkinTable    (networking, rules, bots, per-viewer snapshots)
// ===========================================================================================

// ---- 1. CARD MODEL ----------------------------------------------------------------------
enum MkKind { Monster, Curse, Class, Race, Super, Enhancer, Wander, Item, OneShot, LevelUp, Spell }
enum MkSlot { None, Head, Armor, Foot, Hand, TwoHand, Big }

// One card definition. Several physical cards (Copies) can share one definition.
sealed class MkDef
{
    public string Key = "", Name = "", Em = "", Text = "";
    public MkKind Kind;
    public bool Door;                 // true = door deck, false = treasure deck
    public int Lvl, Lvls = 1, Tr = 1; // monster: level, levels gained when killed, treasures dropped
    public string Bad = "";           // monster Bad Stuff / curse effect, e.g. "lvl:2;item:1" (see MunchkinTable.ApplyBad)
    public string Vs = ""; public int VsN;   // monster: +VsN level against a class/race key
    public bool Undead, Sea;          // monster tags (Undead Uprising / High Seas twists)
    public int Bonus, Gold, Esc, UBonus;     // items: combat bonus, sale value, run-away bonus, extra bonus vs Undead
    public MkSlot Slot;
    public string Req = "";           // item requires this class/race key
    public bool Ship, Gadget;         // pirates: Ship (Big item); space: Gadget with power cell
    public int Burst;                 // gadget: extra bonus when fired (once per combat, then it must be recharged)
    public string Fx = "";            // one-shot / spell / super effect code
    public int N;                     // effect magnitude (spell power, enhancer treasure bonus, cards drawn...)
    public int Cost;                  // spell: hand-size cost (fatigue)
    public int Copies = 1;
}

// ---- 2. CARD DATA ------------------------------------------------------------------------
// Each edition = Base() + its own extra set (Undead(), Space(), Pirates(), Wizards()).
static class MkCards
{
    public static readonly string[] Editions = { "base", "undead", "space", "pirates", "wizards" };

    public static List<MkDef> Build(string ed)
    {
        var l = new List<MkDef>();
        l.AddRange(BaseDoors()); l.AddRange(BaseTreasures());
        switch (ed)
        {
            case "undead": l.AddRange(Undead()); break;
            case "space": l.AddRange(Space()); break;
            case "pirates": l.AddRange(Pirates()); break;
            case "wizards": l.AddRange(Wizards()); break;
        }
        return l;
    }

    // Human-readable text for a Bad Stuff / curse code ("lvl:2;item:1").
    public static string BadText(string code)
    {
        if (string.IsNullOrEmpty(code)) return "";
        var parts = new List<string>();
        foreach (var x in code.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = x.Split(':'); int n = kv.Length > 1 && int.TryParse(kv[1], out var q) ? q : 1;
            parts.Add(kv[0] switch
            {
                "lvl" => n == 1 ? "Lose a level" : $"Lose {n} levels",
                "item" => n == 1 ? "Lose your best item" : $"Lose your {n} best items",
                "head" => "Lose your headgear", "armor" => "Lose your armor", "foot" => "Lose your footgear",
                "hands" => "Lose the items in your hands", "big" => "Lose a Big item",
                "hand" => $"Discard {n} hand card{(n == 1 ? "" : "s")}", "handall" => "Discard your whole hand",
                "class" => "Lose your class", "race" => "Lose your race",
                "sink" => "Your ship sinks (no ship: lose a level)", "spells" => "Discard your spells (none: lose a level)",
                "gadget" => "Lose a gadget (none: lose a level)", "death" => "YOU DIE", _ => x
            });
        }
        return string.Join(", ", parts);
    }

    static string Slug(string n) => new string(n.ToLowerInvariant().Where(char.IsLetter).ToArray());

    // ---- tiny constructors so the card lists below stay readable ----
    static MkDef Mon(string n, string e, int lvl, int lvls, int tr, string bad, string tx = "", int c = 1, string vs = "", int vsn = 0, bool und = false, bool sea = false) =>
        new() { Key = Slug(n), Name = n, Em = e, Kind = MkKind.Monster, Door = true, Lvl = lvl, Lvls = lvls, Tr = tr, Bad = bad, Text = tx, Copies = c, Vs = vs, VsN = vsn, Undead = und, Sea = sea };
    static MkDef Cur(string n, string e, string bad, string tx, int c = 1) =>
        new() { Key = Slug(n), Name = n, Em = e, Kind = MkKind.Curse, Door = true, Bad = bad, Text = tx, Copies = c };
    static MkDef Cls(string key, string n, string e, string tx, int c = 2) =>
        new() { Key = key, Name = n, Em = e, Kind = MkKind.Class, Door = true, Text = tx, Copies = c };
    static MkDef Rac(string key, string n, string e, string tx, int c = 2) =>
        new() { Key = key, Name = n, Em = e, Kind = MkKind.Race, Door = true, Text = tx, Copies = c };
    static MkDef Sup(string n, string e, string fx, string tx, int c = 1) =>
        new() { Key = Slug(n), Name = n, Em = e, Kind = MkKind.Super, Door = true, Fx = fx, Text = tx, Copies = c };
    static MkDef Enh(string n, string e, int bonus, int trb, string tx, int c = 2) =>
        new() { Key = Slug(n), Name = n, Em = e, Kind = MkKind.Enhancer, Door = true, Bonus = bonus, N = trb, Text = tx, Copies = c };
    static MkDef Wan(string n, string e, string tx, int c = 1) =>
        new() { Key = Slug(n), Name = n, Em = e, Kind = MkKind.Wander, Door = true, Text = tx, Copies = c };
    static MkDef Itm(string n, string e, MkSlot sl, int bonus, int gold, string tx = "", int c = 1, int esc = 0, int ub = 0, string req = "") =>
        new() { Key = Slug(n), Name = n, Em = e, Kind = MkKind.Item, Door = false, Slot = sl, Bonus = bonus, Gold = gold, Text = tx, Copies = c, Esc = esc, UBonus = ub, Req = req };
    static MkDef Shp(string n, string e, int bonus, int gold, string tx, int c = 1) =>
        new() { Key = Slug(n), Name = n, Em = e, Kind = MkKind.Item, Door = false, Slot = MkSlot.Big, Bonus = bonus, Gold = gold, Text = tx, Copies = c, Ship = true };
    static MkDef Gad(string n, string e, MkSlot sl, int bonus, int burst, int gold, string tx, int c = 1, int esc = 0) =>
        new() { Key = Slug(n), Name = n, Em = e, Kind = MkKind.Item, Door = false, Slot = sl, Bonus = bonus, Burst = burst, Gold = gold, Text = tx, Copies = c, Gadget = true, Esc = esc };
    static MkDef Gld(string n, string e, int gold, string tx, int c = 1, string fx = "") =>
        new() { Key = Slug(n), Name = n, Em = e, Kind = MkKind.Item, Door = false, Slot = MkSlot.None, Gold = gold, Text = tx, Copies = c, Fx = fx };
    // one-shot: fx "" = +bonus for the heroes, "monster" = monster -N, "escape", "draw" (N cards), "recharge"
    static MkDef One(string n, string e, int bonus, int gold, string tx, int c = 1, string fx = "", int nn = 0, int ub = 0) =>
        new() { Key = Slug(n), Name = n, Em = e, Kind = MkKind.OneShot, Door = false, Bonus = bonus, Gold = gold, Text = tx, Copies = c, Fx = fx, N = nn, UBonus = ub };
    static MkDef Up(string n, string e, string tx, int c = 1) =>
        new() { Key = Slug(n), Name = n, Em = e, Kind = MkKind.LevelUp, Door = false, Text = tx, Copies = c };
    // spell: fx "bonus" (+N heroes), "shrink" (monster -N), "escape"; Cost = hand-size fatigue
    static MkDef Spl(string n, string e, string fx, int nn, int cost, string tx, int c = 1) =>
        new() { Key = Slug(n), Name = n, Em = e, Kind = MkKind.Spell, Door = false, Fx = fx, N = nn, Cost = cost, Gold = 200, Text = tx, Copies = c };

    // ===== BASE DOOR CARDS (shared by every edition) =====
    static IEnumerable<MkDef> BaseDoors() => new[]
    {
        // --- monsters: name, art, level, levels gained, treasures, bad stuff, flavour ---
        Mon("Damp Blob","🟢",1,1,1,"lvl:1","It was a puddle. Then it developed opinions."),
        Mon("Cave Hamster","🐹",2,1,1,"lvl:1","Cheeks full of regret."),
        Mon("Rubber Duck Lord","🦆",2,1,1,"hand:1","Squeaks with unearned authority."),
        Mon("Pillow Bear","🧸",3,1,1,"head","Hugs until your hat gives up."),
        Mon("Haunted Teapot","🫖",3,1,1,"class","Spills your identity."),
        Mon("Gloom Moth","🦋",3,1,1,"hand:2","Eats your plans."),
        Mon("Shadow Cat","🐈‍⬛",4,1,1,"lvl:1","Silently judges you."),
        Mon("Library Ooze","📚",4,1,1,"handall","Overdue fines, in goo form."),
        Mon("Tax Gremlin","👺",4,1,2,"hand:2","Has a form for that."),
        Mon("Soggy Mimic","🧰",4,1,2,"item:1","Looks like treasure. Is lunch."),
        Mon("Fang Rabbit","🐇",5,1,2,"lvl:1;hand:1","Cute until it moves."),
        Mon("Cheese Wraith","🧀",5,1,2,"item:1","Smells haunted. Smells good, too."),
        Mon("Mushroom Choir","🍄",5,1,2,"race","Sings you out of your family tree."),
        Mon("Rusty Paladin","🛡️",5,1,2,"armor","Squeaks righteously.",1,"pickpocket",3),
        Mon("Mud Troll","🧌",6,1,2,"lvl:2","Bath day is not a thing here."),
        Mon("Thunder Goat","🐐",6,1,2,"foot","Headbutts footwear out of spite."),
        Mon("Dungeon Janitor","🧹",6,1,2,"hand:3","Sweeps your hand away."),
        Mon("Bog Hag","🧙‍♀️",7,1,2,"lvl:2","Her soup is mostly boots."),
        Mon("Candle Knight","🕯️",7,1,2,"head;lvl:1","Melts under pressure. Yours."),
        Mon("Titan Snail","🐌",7,1,2,"lvl:1;foot","Slow, but it has already won."),
        Mon("Lava Newt","🦎",8,1,3,"lvl:2;item:1","Hot-headed, hot-tailed."),
        Mon("Snow Brute","🥶",8,1,3,"armor;lvl:1","Chills your wardrobe."),
        Mon("Hornet Queen","🐝",9,2,3,"lvl:2","Throws a very painful party."),
        Mon("Stone Golem","🗿",9,2,3,"item:2","Heavy sleeper, heavier fists."),
        Mon("Mega Tarantula","🕷️",9,2,3,"lvl:2;hand:2","Eight legs, eight grudges.",1,"duelist",-2),
        Mon("Grand Wyrmling","🐉",10,2,3,"death","Small for a dragon. Big for you."),
        Mon("Gargoyle Landlord","🏚️",11,2,3,"item:2;lvl:1","Rent is due in teeth."),
        Mon("Bureaucrat Demon","😈",12,2,4,"death","Your soul is missing a stamp."),
        Mon("Colossal Toad","🐸",13,2,4,"death","Ribbit. (Translation: no.)"),
        Mon("Mammoth Behemoth","🦣",16,3,5,"death","Hasn't heard of extinction."),
        Mon("Pocket Dragon","🐲",6,1,2,"lvl:1;hand:1","Fits in a pocket. Not in your plans."),
        Mon("Sock Goblin","🧦",1,1,1,"hand:1","Steals one of each pair."),
        Mon("Moss Giant","🌿",8,1,3,"lvl:1;foot","Slow, green, and surprisingly rude."),
        Mon("Sewer Alligator","🐊",7,1,2,"item:1","Urban legend, now with teeth."),
        // --- curses: applied at once when kicked; others can be played from hand on rivals ---
        Cur("Gravity Hiccup","⬇️","lvl:1","You sink one level.",2),
        Cur("Butterfingers","🧈","item:1","Your best item slips away.",2),
        Cur("Hat Thief Wind","🌬️","head","Lose your headgear."),
        Cur("Shoe Swap","👞","foot","Lose your footgear."),
        Cur("Leaky Pockets","🕳️","hand:2","Discard 2 cards from hand.",2),
        Cur("Identity Crisis","🎭","class","Lose your class."),
        Cur("Heritage Recall","🧬","race","Lose your race."),
        Cur("Armor Rust","🦠","armor","Lose your armor."),
        Cur("Cosmic Audit","📉","lvl:2","Lose two levels. The universe checked."),
        Cur("Too Heavy to Hold","🏋️","big","Lose a Big item."),
        // --- classes (max 1 unless you hold Twin Calling) ---
        Cls("duelist","Duelist","🤺","Wins ties in combat."),
        Cls("pickpocket","Pickpocket","🧤","Pilfer: once a turn discard a card and roll 4+ to steal a carried item (fail: lose a level)."),
        Cls("mender","Mender","✨","Salve: discard a card for +2 to a fight you are in (twice per fight)."),
        Cls("minstrel","Minstrel","🎻","Lullaby: discard a card to give any monster -2 (twice per fight)."),
        // --- races (max 1 unless you hold Blended Blood) ---
        Rac("stoutling","Stoutling","⛏️","Any number of Big items. Hand limit 6."),
        Rac("wispfolk","Wispfolk","🧝","+1 to run-away rolls. +1 level when you help win a fight."),
        Rac("burrower","Burrower","🐇","Sell one item for double once a turn. Reroll one failed escape per turn."),
        Rac("gnarlkin","Gnarlkin","👹","+1 combat strength, but -1 to run-away rolls."),
        // --- dual cards ---
        Sup("Twin Calling","🌓","class","Lets you hold a second class."),
        Sup("Blended Blood","🧬","race","Lets you hold a second race."),
        // --- monster enhancers and wandering monster ---
        Enh("Extra Crispy","🔥",3,0,"A monster gets +3."),
        Enh("Hangry","😠",2,0,"A monster gets +2.",3),
        Enh("Supersized","🏔️",5,1,"A monster gets +5 and drops 1 more treasure.",1),
        Enh("Sleepy","😴",-2,0,"A monster gets -2."),
        Enh("Hatchling","🥚",-4,0,"A monster gets -4."),
        Wan("Plus One Friend","➕","Add a monster from YOUR hand to any fight."),
        Wan("Uninvited Guest","🚪","Add a monster from YOUR hand to any fight.")
    };

    // ===== BASE TREASURE CARDS =====
    static IEnumerable<MkDef> BaseTreasures() => new[]
    {
        // --- headgear ---
        Itm("Soup-Pot Helm","🍲",MkSlot.Head,1,100,"Smells of Tuesday.",2),
        Itm("Horned Bucket","🪣",MkSlot.Head,2,300,"Intimidating, if you squint.",2),
        Itm("Plumed Visor","⛑️",MkSlot.Head,3,500,"Feather not included."),
        Itm("Crown of Questionable Taste","👑",MkSlot.Head,4,700,"Jewels glued on by a committee."),
        // --- armor ---
        Itm("Quilted Bathrobe","🧥",MkSlot.Armor,1,100,"Fluffy but brave.",2),
        Itm("Scale Raincoat","🥋",MkSlot.Armor,2,300,"Shiny when wet.",2),
        Itm("Dragonhide Duster","🦺",MkSlot.Armor,3,500,"Pre-owned by a dragon."),
        Itm("Brass Dinner Plate","🍽️",MkSlot.Armor,4,800,"Strapped to your chest. Gravy proof."),
        // --- footgear ---
        Itm("Sticky Clogs","👞",MkSlot.Foot,1,100,"Slow but sure.",2),
        Itm("Sprint Sandals","🩴",MkSlot.Foot,1,200,"+1 to run away.",2,1),
        Itm("Boots of Hurry","🥾",MkSlot.Foot,2,400,"+1 to run away.",1,1),
        Itm("Cloudstep Slippers","👟",MkSlot.Foot,3,600,"Squeak-free and fluffy."),
        // --- one-handed ---
        Itm("Rusty Spatula","🍳",MkSlot.Hand,1,100,"Flips foes. Eventually.",2),
        Itm("Mace of Mild Annoyance","🔨",MkSlot.Hand,2,300,"Hits like a firm suggestion.",2),
        Itm("Broom of Menace","🧹",MkSlot.Hand,2,300,"Sweeps the floor with enemies."),
        Itm("Moonlit Dagger","🗡️",MkSlot.Hand,3,500,"Glows when it is bedtime."),
        Itm("Tower Lid Shield","🛡️",MkSlot.Hand,2,300,"Doubles as a pot lid."),
        Itm("Duelist's Rapier","🤺",MkSlot.Hand,4,600,"Only a Duelist can wield it.",1,0,0,"duelist"),
        // --- two-handed ---
        Itm("Longbow of Reach","🏹",MkSlot.TwoHand,3,400,"Reaches things. Mostly."),
        Itm("Lumber Axe","🪓",MkSlot.TwoHand,4,600,"Chops. Anything."),
        Itm("Banner Pole of Doom","🚩",MkSlot.TwoHand,5,800,"A pole. A banner. Doom."),
        // --- Big items ---
        Itm("Pet Rock Cart","🪨",MkSlot.Big,3,400,"Rolls over opposition."),
        Itm("Riding Boar","🐗",MkSlot.Big,3,400,"Grumpy steed."),
        Itm("War Wagon","🛒",MkSlot.Big,4,600,"One wheel squeaks."),
        // --- one-shot cards (discard after use) ---
        One("Potion of Pep","🧪",2,100,"+2 for the heroes.",4),
        One("Brew of Bravado","⚗️",3,200,"+3 for the heroes.",2),
        One("Dragon-Pepper Draught","🌶️",5,300,"+5 for the heroes."),
        One("Glitter Bomb","✨",0,200,"The monster gets -3.",2,"monster",3),
        One("Sticky Net","🕸️",0,300,"The monster gets -4.",1,"monster",4),
        One("Smoke Pellet","🌫️",0,100,"Your side escapes automatically.",2,"escape"),
        One("Dusty Lucky Dip","🎁",0,100,"Draw 2 treasures.",1,"draw",2),
        // --- go up a level ---
        Up("Lucky Epiphany","⭐","Go up a level (never the winning one).",2),
        Up("Surprise Promotion","🎖️","Go up a level (never the winning one)."),
        Up("Cosmic Nod","🌟","Go up a level (never the winning one)."),
        // --- sell-only trinkets ---
        Gld("Gilded Gnome","🪆",400,"Sell it. It won't miss you.",2),
        Gld("Jar of Pearls","🫙",600,"Sell it for a level.",1),
        Gld("Singing Fish Trophy","🐟",300,"Still sings.",2),
        Gld("Golden Spoon","🥄",200,"For very rich soup.",2)
    };

    // ===== UNDEAD UPRISING: Graveyard twist (dead players' gear lands there) =====
    static IEnumerable<MkDef> Undead() => new[]
    {
        Mon("Cemetery Cat","🐈",2,1,1,"lvl:1","Nine lives, all of them dead.",2,"",0,true),
        Mon("Rattlebone Hound","🦴",4,1,1,"lvl:1","Fetches. Then keeps.",2,"",0,true),
        Mon("Shambling Postman","🧟",3,1,1,"hand:2","Delivers hand-lost letters.",2,"",0,true),
        Mon("Grave Dandy","🎩",6,1,2,"armor","Dies well-dressed. Often.",2,"",0,true),
        Mon("Banshee Choir","👻",7,1,2,"lvl:2","Off-key on purpose.",2,"",0,true),
        Mon("Wrapped Auditor","🧻",8,1,3,"death","Checks your books to death.",1,"",0,true),
        Mon("Pallbearer Brute","🪦",9,2,3,"death","Carries you out feet first.",1,"",0,true),
        Mon("Crypt Butler","🍽️",6,1,2,"death","Will see you out. Permanently.",1,"",0,true),
        Mon("Count Sippy","🧛",10,2,3,"lvl:2;class","Prefers his blood with a straw.",1,"",0,true),
        Mon("Hollow Horseman","🐎",11,2,3,"death","Lost his head over you.",1,"",0,true),
        Mon("Bone Drake","🐲",12,2,4,"death","Now a skeletal dragon of class.",1,"",0,true),
        Mon("Lich of Late Fees","💀",15,3,5,"death","Your debt outlives you.",1,"",0,true),
        Cur("Grave Chill","🥶","lvl:2","Lose two levels."),
        Cur("Restless Collector","🪦","item:1","The dead want your best item."),
        Cls("gravewarden","Gravewarden","⚰️","+2 against Undead. Loot 2 from the Graveyard after killing Undead.",2),
        Rac("wraithborn","Wraithborn","👻","+2 to run-away rolls.",2),
        Itm("Bone Club","🦴",MkSlot.Hand,3,400,"Rattles authority."),
        Itm("Silver Stake","🪵",MkSlot.Hand,2,400,"+3 more against Undead.",1,0,3),
        Itm("Coffin-Lid Shield","⚰️",MkSlot.Hand,2,300,"Surprisingly spacious."),
        Itm("Lantern of Souls","🏮",MkSlot.Head,2,300,"Burns bright against the dead.",1,0,1),
        Itm("Shroud Cloak","🧣",MkSlot.Armor,3,500,"Pre-haunted."),
        One("Holy Water Flask","💧",2,200,"+2, or +6 against Undead.",2,"",0,4),
        One("Grave Salt","🧂",0,200,"Monster -3 (-6 against Undead).",2,"monster",3,3),
        Gld("Cursed Coin","🪙",500,"Sells fine. Haunts later.",1)
    };

    // ===== STARSHIP MUNCHKINS: Gadget twist (power cells; recharge by discarding a card) =====
    static IEnumerable<MkDef> Space() => new[]
    {
        Mon("Hull Mite","🪲",2,1,1,"hand:1","Gnaws the paperwork."),
        Mon("Static Jelly","🪼",3,1,1,"lvl:1","Zaps in the elevator."),
        Mon("Plasma Pigeon","🕊️",4,1,1,"hand:2","Coos in ultraviolet."),
        Mon("Rogue Vacuum Bot","🤖",5,1,2,"item:1","Cleans out your pockets."),
        Mon("Asteroid Gnawer","☄️",6,1,2,"foot","Snacks on boots."),
        Mon("Hull Crab","🦀",7,1,2,"armor;lvl:1","Pinches plating."),
        Mon("Moon Whale","🐋",8,1,3,"lvl:2","Song of sorrow, weight of lead."),
        Mon("Photon Hydra","🔆",9,2,3,"lvl:2","Each head has a flashlight."),
        Mon("Void Lurker","🌑",11,2,3,"death","Dark, quiet, and hungry."),
        Mon("Mothership Mom","🛸",16,3,5,"death","Is not angry. Just disappointed. Heavily armed.",1),
        Cur("Airlock Slip","🚪","lvl:1","Lose a level."),
        Cur("Solar Flare","☀️","gadget","Fries your best gadget (none: lose a level)."),
        Cls("pilot","Pilot","🚀","+2 to run-away rolls.",1),
        Cls("engineer","Engineer","🔧","Recharge one gadget free each turn. Gadget bursts +1.",1),
        Rac("xenoid","Xenoid","👽","+1 combat strength per equipped gadget (max +2).",2),
        Rac("cyborg","Cyborg","🦾","Hand limit +2.",1),
        Gad("Photon Blaster","🔫",MkSlot.Hand,1,5,500,"Fire: +5 once per fight, then recharge."),
        Gad("Pulse Gauntlet","🥊",MkSlot.Hand,1,4,400,"Fire: +4 once per fight, then recharge."),
        Gad("Grav Boots","🧲",MkSlot.Foot,1,3,400,"Fire: +3. +1 to run away.",1,1),
        Gad("Jet Pack","🎒",MkSlot.Armor,1,4,500,"Fire: +4 once per fight."),
        Gad("Neuro Helm","🧠",MkSlot.Head,1,4,500,"Fire: +4 once per fight."),
        Gad("Tractor Beam","📡",MkSlot.TwoHand,2,6,700,"Fire: +6 once per fight."),
        Gad("Mini Black Hole","⚫",MkSlot.Hand,0,8,900,"Fire: +8 once per fight."),
        Itm("Space Suit","🧑‍🚀",MkSlot.Armor,3,400,"Airtight. Mostly."),
        One("Nano-Swarm","🐜",4,200,"+4 for the heroes.",1),
        One("Stasis Grenade","💣",0,200,"The monster gets -4.",1,"monster",4),
        One("Spare Power Cell","🔋",0,100,"Recharge all your gadgets for free.",2,"recharge")
    };

    // ===== HIGH SEAS MUNCHKINS: Ship + Plunder twist =====
    static IEnumerable<MkDef> Pirates() => new[]
    {
        Mon("Parrot Mob","🦜",3,1,1,"hand:2","Squawks your secrets."),
        Mon("Plank Walker","🏴‍☠️",5,1,2,"lvl:1","Insists you go first."),
        Mon("Barnacle Beast","🦪",3,1,1,"sink","Clings to hulls.",1,"",0,false,true),
        Mon("Grumpy Crab Admiral","🦀",4,1,1,"lvl:1;sink","Orders sideways attacks.",1,"",0,false,true),
        Mon("Giant Squidlet","🦑",6,1,2,"sink","Only a squidlet. Metaphorically.",1,"",0,false,true),
        Mon("Harbour Shark","🦈",7,1,2,"lvl:1;sink","Charges docking fees.",1,"",0,false,true),
        Mon("Tide Serpent","🐍",9,2,3,"sink;lvl:1","Ties your ship in knots.",1,"",0,false,true),
        Mon("Ghost-Ship Skipper","☠️",10,2,3,"item:1;sink","Sails without a sea.",1,"",0,false,true),
        Mon("Grand Leviathan","🐋",15,3,5,"death","The sea's landlord.",1,"",0,false,true),
        Cur("Rogue Wave","🌊","sink","Your ship sinks (no ship: lose a level).",2),
        Cur("Mutiny!","🏴‍☠️","item:1;sink","Lose your best item, and the crew sinks the ship.",1),
        Cls("buccaneer","Buccaneer","⚔️","+2 combat strength while a Ship is equipped.",1),
        Cls("navigator","Navigator","🧭","+2 to run-away rolls. Your ship cannot be sunk.",1),
        Rac("merfolk","Merfolk","🧜","+3 against Sea monsters.",2),
        Shp("Leaky Dinghy","🛶",1,200,"Ship (Big). Plunder: +1 treasure on a win.",2),
        Shp("Salty Sloop","⛵",3,500,"Ship (Big). Plunder: +1 treasure on a win.",2),
        Shp("Dreadnought Galleon","🚢",5,800,"Ship (Big). Plunder: +1 treasure on a win.",1),
        Itm("Cutlass","🗡️",MkSlot.Hand,3,400,"Rusty but sincere."),
        Itm("Tricorn Hat","🎩",MkSlot.Head,2,300,"Three corners, zero shame."),
        Itm("Peg-Leg Boot","🦿",MkSlot.Foot,2,200,"Stompy. +1 to run away.",1,1),
        Itm("Spyglass Eyepatch","🔭",MkSlot.Head,1,200,"Sees far. +1 to run away.",1,1),
        One("Cannonball Crate","💣",0,200,"The monster gets -5.",2,"monster",5),
        One("Treasure Map","🗺️",0,100,"Draw 2 treasures.",2,"draw",2),
        Gld("Chest of Doubloons","🪙",800,"Shiny, heavy, valuable.",2)
    };

    // ===== WIZARD ACADEMY MUNCHKINS: Spell twist (cast from hand once per fight; costs hand size) =====
    static IEnumerable<MkDef> Wizards() => new[]
    {
        Mon("Animated Textbook","📕",3,1,1,"spells","Bites ankles. Cites sources."),
        Mon("Rogue Familiar","🐈",4,1,1,"spells","Ran away from its wizard."),
        Mon("Homework Golem","📝",5,1,2,"hand:2","Due yesterday."),
        Mon("Detention Warden","🔔",6,1,2,"lvl:1","Ring. Ring. Doom."),
        Mon("Exam Hydra","🐉",8,1,3,"lvl:2","Every head wants a different answer."),
        Mon("Proctor Wraith","👻",9,2,3,"item:1;spells","Eyes on your paper."),
        Mon("Dean of Doom","🧙‍♂️",14,2,4,"death","Your grades are final."),
        Cur("Pop Quiz","📝","hand:2;spells","Discard 2 hand cards and your spells."),
        Cur("Hex of Forgetting","🌫️","spells","Discard your spells (none: lose a level)."),
        Cls("magus","Magus","🧙","Spells give +1 more and cost 1 less hand size.",2),
        Rac("inkling","Inkling","🦉","Your first spell each turn costs no hand size.",2),
        Itm("Pointy Hat","🧙",MkSlot.Head,2,300,"Taller than your problems."),
        Itm("Spell-Stitched Robe","🥻",MkSlot.Armor,2,400,"Washable. Unlike curses."),
        Itm("Wand of Wobbling","🪄",MkSlot.Hand,2,300,"Aim and hope."),
        Itm("Oak Staff","🦯",MkSlot.TwoHand,3,400,"Walks. Whacks."),
        Gld("Tome of Refills","📖",400,"While carried, your spells cost 1 less hand size.",1,"tome"),
        Spl("Spark","🔥","bonus",3,1,"Heroes +3. Costs 1 hand size.",2),
        Spl("Pinch of Sparkle","💫","bonus",2,0,"Heroes +2. Free!",2),
        Spl("Veil of Valor","🛡️","bonus",5,2,"Heroes +5. Costs 2 hand size.",1),
        Spl("Mirror Image","🪞","bonus",4,1,"Heroes +4. Costs 1 hand size.",1),
        Spl("Frost Lance","❄️","shrink",4,1,"Monster -4. Costs 1 hand size.",2),
        Spl("Greater Fireball","☄️","shrink",7,3,"Monster -7. Costs 3 hand size.",1),
        Spl("Vanish Step","🌀","escape",0,1,"Your side escapes automatically. Costs 1.",1)
    };
}

// ---- 3. GAME HELPER TYPES -----------------------------------------------------------------

// One seat at the table.
sealed class MkPlayer
{
    public string Name = "";
    public TClient? C;
    public bool Taken, Bot, Dead;
    public int Level = 1, Fatigue;                           // Fatigue = hand-size cost of spells cast (resets on your next turn)
    public List<int> Hand = new(), Equipped = new(), Carried = new();   // card ids; Carried = on the table but not equipped
    public int Class = -1, Class2 = -1, Race = -1, Race2 = -1;          // card ids in play (-1 = none)
    public int SupC = -1, SupR = -1;                         // "Twin Calling" / "Blended Blood" cards in play (allow a 2nd class / race)
    public HashSet<int> Spent = new();                       // gadgets that have no power left (need recharging)
    public bool Pilfered, DoubleSold, Rerolled, InkUsed, FreeCharge;     // once-per-turn ability flags
    public void ResetGame()
    {
        Level = 1; Fatigue = 0; Dead = false;
        Hand = new(); Equipped = new(); Carried = new(); Spent = new();
        Class = Class2 = Race = Race2 = SupC = SupR = -1;
        Pilfered = DoubleSold = Rerolled = InkUsed = FreeCharge = false;
    }
}

// The fight that is currently happening.
sealed class MkCombat
{
    public int Fighter, Helper = -1;
    public List<int> Mons = new(), Enh = new();              // monster cards and enhancers (monster side)
    public int PlBonus, MonMinus;                            // one-shot / spell / ability modifiers
    public List<string> Chips = new();                       // human-readable list of modifiers for the UI
    public int Stage;                                        // 0 = Open (heroes prepare), 1 = Window (others may react), 2 = Run (fleeing)
    public HashSet<int> Passed = new(), Cast = new(), AutoEsc = new(), Fired = new(), Considered = new();
    public Dictionary<int, int> Offers = new();              // seat -> treasures they ask for helping
    public Dictionary<int, int> Salve = new(), Lull = new(), BotActs = new();
    public bool Asked, AskedOnce, Plunder;
    public int AskTicks, HelperTr;
    public long WinEnd, NextAt;
    public List<int[]> RunQ = new();                         // [seat, monster index] rolls still to do
}

// A decision somebody has to make before the game continues: loot a corpse, or pick from the Graveyard.
sealed class MkPend
{
    public string Kind = "loot";       // "loot" | "grave"
    public int Seat;                   // who must choose now
    public List<int> Pool = new(), Pickers = new();
    public int Idx, Left;              // loot: index into Pickers; grave: picks left
    public long Deadline;
}

// ---- 4. THE TABLE ----------------------------------------------------------------------------
// One Munchkin table: 4 seats (humans and/or bots). Solo tables are private (you + 3 bots).
// Every public entry point takes _lock; Tick() runs under the same lock.
sealed class MunchkinTable
{
    enum Ph { Lobby, Play, Over }
    enum Tp { Kick, Combat, Step2, End, Charity }   // turn phase: kick door / fight / look-or-loot / free actions / charity
    record ChatLine(string N, string M, int Seat);

    readonly object _lock = new();
    readonly MkPlayer[] P = { new(), new(), new(), new() };
    readonly List<TClient> _spec = new();
    readonly bool _solo;
    readonly string _ed;
    readonly Random _rng = new();
    readonly List<string> _log = new();
    readonly List<ChatLine> _chat = new();
    readonly List<MkDef> _defs = new();            // card id -> definition
    readonly List<MkDef> _uniq = new();            // distinct definitions (sent to the client once)
    readonly int[] _cardDef;                       // card id -> index into _uniq
    readonly int _tick;                            // bot / timer period (MK_TICK_MS env var for tests, default 700)
    readonly long _winMs, _pendMs;                 // reaction window and decision timeouts (scaled with the tick)

    Ph _ph = Ph.Lobby;
    Tp _tp = Tp.Kick;
    List<int> _door = new(), _treas = new(), _doorDisc = new(), _treasDisc = new(), _grave = new();
    int _cur, _winner = -1, _face = -1, _botActs, _turnNo, _rollSeq, _rollBy, _die;
    string _faceNote = "";
    bool _botCursed;
    MkCombat? _cb;
    MkPend? _pend;

    static long Now => Environment.TickCount64;
    MkDef D(int id) => _defs[id];

    public MunchkinTable(bool solo, string edition)
    {
        _solo = solo;
        _ed = MkCards.Editions.Contains(edition) ? edition : "base";
        _tick = int.TryParse(Environment.GetEnvironmentVariable("MK_TICK_MS"), out var t) && t >= 5 ? t : 700;
        _winMs = _tick * 21L; _pendMs = _tick * 36L;
        var cardDef = new List<int>();
        foreach (var d in MkCards.Build(_ed))
        {
            _uniq.Add(d);
            for (int i = 0; i < d.Copies; i++) { _defs.Add(d); cardDef.Add(_uniq.Count - 1); }
        }
        _cardDef = cardDef.ToArray();
    }

    public object Info(int id)
    {
        lock (_lock)
            return new
            {
                id,
                players = P.Count(s => s.C != null),
                max = 4,
                spectators = _spec.Count,
                state = _ph switch { Ph.Lobby => "Waiting for players", Ph.Play => "In game", _ => "Game over" },
                names = P.Where(s => s.C != null).Select(s => s.Name).ToList()
            };
    }

    // ================= networking =================

    // Bot / timer loop: one Tick() per period, under the table lock.
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_tick));
            while (await timer.WaitForNextTickAsync(ct))
                lock (_lock)
                {
                    try { if (Tick()) Broadcast(); }
                    catch (Exception ex) { Console.WriteLine("Munchkin tick error: " + ex); }
                }
        }
        catch (OperationCanceledException) { }
    }

    public async Task HandleClientAsync(WebSocket ws, CancellationToken ct)
    {
        var c = new TClient { Ws = ws };
        var pump = c.PumpAsync();
        c.Send(DefsMessage());
        var buf = new byte[4096];
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var r = await ws.ReceiveAsync(buf, ct);
                if (r.MessageType == WebSocketMessageType.Close) break;
                if (!r.EndOfMessage) continue;
                try { OnMessage(c, JsonDocument.Parse(buf.AsMemory(0, r.Count)).RootElement); }
                catch (JsonException) { }
            }
        }
        catch { }
        finally
        {
            Leave(c);
            c.Stop();
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { }
        }
    }

    static byte[] Json(object o) => JsonSerializer.SerializeToUtf8Bytes(o);
    void Err(TClient c, string m) => c.Send(Json(new { t = "err", m }));

    // Sent once on connect: every card definition (public information) + which definition each card id uses.
    byte[] DefsMessage() => Json(new
    {
        t = "defs",
        ed = _ed,
        cards = _cardDef,
        defs = _uniq.Select(d => new
        {
            k = d.Key, n = d.Name, e = d.Em, kd = d.Kind.ToString(), door = d.Door, tx = d.Text,
            lv = d.Lvl, ls = d.Lvls, tr = d.Tr, bd = MkCards.BadText(d.Bad), bn = d.Bonus, gd = d.Gold, esc = d.Esc, ub = d.UBonus,
            sl = d.Slot.ToString(), rq = d.Req, ship = d.Ship, gad = d.Gadget, bu = d.Burst, fx = d.Fx, nn = d.N, co = d.Cost,
            und = d.Undead, sea = d.Sea, vs = d.Vs, vsn = d.VsN
        })
    });

    void Broadcast()
    {
        for (int i = 0; i < 4; i++) P[i].C?.Send(Snapshot(i));
        foreach (var c in _spec) c.Send(Snapshot(4));
    }

    static string Clean(string? s, int max) => new string((s ?? "").Where(ch => !char.IsControl(ch)).Take(max).ToArray()).Trim();
    static int Int(JsonElement m, string key, int def = -1) =>
        m.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : def;
    static string Str(JsonElement m, string key) =>
        m.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    static List<int>? IntList(JsonElement m, string key)
    {
        if (!m.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() > 40) return null;
        var l = new List<int>();
        foreach (var x in v.EnumerateArray())
        {
            if (x.ValueKind != JsonValueKind.Number || !x.TryGetInt32(out var k)) return null;
            l.Add(k);
        }
        return l;
    }

    void OnMessage(TClient c, JsonElement m)
    {
        if (m.ValueKind != JsonValueKind.Object) return;
        var type = Str(m, "t");
        lock (_lock)
        {
            try
            {
                if (type == "join") Join(c, m);
                else if (c.Seat != -1) Handle(c, type, m);
                Broadcast();
            }
            catch (Exception ex) { Console.WriteLine("Munchkin message error: " + ex); }
        }
    }

    void Join(TClient c, JsonElement m)
    {
        if (c.Seat != -1) return;
        var name = Clean(Str(m, "name"), 12);
        if (name.Length == 0) name = "Player";
        if (_solo) { Seat(0, c, name); StartGame(); return; }
        if (_ph == Ph.Lobby)
        {
            int i = Array.FindIndex(P, s => !s.Taken);
            if (i >= 0) { Seat(i, c, name); return; }
        }
        c.Seat = 4; _spec.Add(c);
    }

    void Seat(int i, TClient c, string name)
    {
        var s = P[i];
        s.ResetGame();
        s.C = c; s.Taken = true; s.Bot = false; s.Name = name;
        c.Seat = i;
    }

    // A client left. Mid-game a bot takes over the seat so the others can finish.
    void Leave(TClient c)
    {
        lock (_lock)
        {
            if (c.Seat == -1) return;
            int seat = c.Seat; c.Seat = -1;
            if (seat == 4) { _spec.Remove(c); return; }
            var s = P[seat];
            if (s.C != c) return;
            s.C = null;
            if (_ph == Ph.Play) { s.Bot = true; s.Name += " (bot)"; }
            else if (_ph == Ph.Over) { s.Taken = false; s.Name = ""; s.Bot = false; }
            else { s.Taken = false; s.Name = ""; s.Bot = false; }
            if (P.All(x => x.C == null)) ResetAll();
            Broadcast();
        }
    }

    void ResetAll()
    {
        _ph = Ph.Lobby; _winner = -1; _cb = null; _pend = null;
        for (int i = 0; i < 4; i++) P[i] = new MkPlayer();
        foreach (var sp in _spec.ToList())
        {
            int free = Array.FindIndex(P, x => !x.Taken);
            if (free < 0) break;
            _spec.Remove(sp);
            Seat(free, sp, "Player");
        }
    }

    // ================= message dispatch =================

    void Handle(TClient c, string type, JsonElement m)
    {
        int me = c.Seat;
        switch (type)
        {
            case "chat":
                {
                    if (_solo) return;
                    long now = Now;
                    if (now - c.LastChatMs < 500) return;
                    var text = Clean(Str(m, "m"), 120);
                    if (text.Length == 0) return;
                    c.LastChatMs = now;
                    _chat.Add(new ChatLine(me < 4 ? P[me].Name : "Spectator", text, me));
                    if (_chat.Count > 40) _chat.RemoveAt(0);
                    return;
                }
            case "sit":
                if (me == 4 && _ph == Ph.Lobby && !_solo)
                {
                    int free = Array.FindIndex(P, x => !x.Taken);
                    if (free < 0) { Err(c, "The table is full."); return; }
                    _spec.Remove(c);
                    Seat(free, c, "Player" + (free + 1));
                }
                return;
        }
        if (me == 4) return;

        switch (type)
        {
            case "start":
                if (_ph == Ph.Lobby) StartGame();
                return;
            case "again":
                if (_ph == Ph.Over)
                {
                    _ph = Ph.Lobby; _cb = null; _pend = null;
                    for (int i = 0; i < 4; i++) { if (P[i].Bot) P[i] = new MkPlayer(); else P[i].ResetGame(); }
                    if (_solo) StartGame();
                }
                return;
        }
        if (_ph != Ph.Play) return;

        string? err = null;
        switch (type)
        {
            case "kick": err = Kick(me); break;
            case "trouble": err = Trouble(me, Int(m, "card")); break;
            case "loot": err = Loot(me); break;
            case "end": err = EndTurn(me); break;
            case "play": err = Play(me, Int(m, "card"), Int(m, "target"), Int(m, "with"), false); break;
            case "unequip": err = Unequip(me, Int(m, "card")); break;
            case "sell": err = Sell(me, IntList(m, "cards")); break;
            case "fight": err = Fight(me); break;
            case "pass": err = PassWindow(me); break;
            case "ask": err = AskHelp(me); break;
            case "cancelask": err = CancelAsk(me); break;
            case "offer": err = OfferHelp(me, Int(m, "n")); break;
            case "accept": err = AcceptHelp(me, Int(m, "seat")); break;
            case "ability": err = Ability(me, Str(m, "a"), Int(m, "card"), Int(m, "gadget"), Int(m, "target")); break;
            case "give": err = Give(me, IntList(m, "cards")); break;
            case "pick": err = Pick(me, Int(m, "card")); break;
            case "skip": err = SkipPick(me); break;
        }
        if (err != null) Err(c, err);
    }

    void Log(string s) { _log.Add(s); if (_log.Count > 60) _log.RemoveAt(0); }
    string Nm(int s) => s >= 0 && s < 4 ? P[s].Name : "?";

    // ================= game setup =================

    void StartGame()
    {
        for (int i = 0; i < 4; i++)
            if (!P[i].Taken) P[i] = new MkPlayer { Taken = true, Bot = true, Name = "Bot " + (i + 1) };
            else P[i].ResetGame();
        _log.Clear(); _winner = -1; _cb = null; _pend = null; _grave = new(); _doorDisc = new(); _treasDisc = new();
        var all = Enumerable.Range(0, _defs.Count).ToList();
        _door = all.Where(i => _defs[i].Door).OrderBy(_ => _rng.Next()).ToList();
        _treas = all.Where(i => !_defs[i].Door).OrderBy(_ => _rng.Next()).ToList();
        for (int i = 0; i < 4; i++)
            for (int k = 0; k < 4; k++) { P[i].Hand.Add(DrawDoor()); P[i].Hand.Add(DrawTreasure()); }
        _cur = 0; _turnNo = 1; _tp = Tp.Kick; _face = -1; _faceNote = ""; _botActs = 0; _botCursed = false;
        _ph = Ph.Play;
        Log("The game begins. Everyone starts at level 1 with 4 door + 4 treasure cards. First to level 10 (by killing a monster) wins!");
    }

    // Draw from a deck; when it runs dry the discard pile is shuffled back in.
    int DrawDoor()
    {
        if (_door.Count == 0) { _door = _doorDisc.OrderBy(_ => _rng.Next()).ToList(); _doorDisc = new(); }
        if (_door.Count == 0) return -1;
        int id = _door[^1]; _door.RemoveAt(_door.Count - 1); return id;
    }
    int DrawTreasure()
    {
        if (_treas.Count == 0) { _treas = _treasDisc.OrderBy(_ => _rng.Next()).ToList(); _treasDisc = new(); }
        if (_treas.Count == 0) return -1;
        int id = _treas[^1]; _treas.RemoveAt(_treas.Count - 1); return id;
    }
    void GiveCards(int s, int doors, int treas)
    {
        for (int i = 0; i < doors; i++) { int id = DrawDoor(); if (id >= 0) P[s].Hand.Add(id); }
        for (int i = 0; i < treas; i++) { int id = DrawTreasure(); if (id >= 0) P[s].Hand.Add(id); }
    }

    // Normal discard goes to the matching discard pile. Cards that are lost by a dead player go to the
    // Graveyard instead (Undead Uprising twist).
    void Discard(int id, bool fromDeath = false)
    {
        if (id < 0) return;
        if (fromDeath && _ed == "undead") { _grave.Add(id); return; }
        if (D(id).Door) _doorDisc.Add(id); else _treasDisc.Add(id);
    }

    // ================= rules helpers =================

    bool Has(int s, string key)
    {
        var p = P[s];
        return (p.Class >= 0 && D(p.Class).Key == key) || (p.Class2 >= 0 && D(p.Class2).Key == key)
            || (p.Race >= 0 && D(p.Race).Key == key) || (p.Race2 >= 0 && D(p.Race2).Key == key);
    }
    bool HasShipEq(int s) => P[s].Equipped.Any(i => D(i).Ship);
    int HandLimit(int s) => Math.Max(2, 5 + (Has(s, "stoutling") ? 1 : 0) + (Has(s, "cyborg") ? 2 : 0) - P[s].Fatigue);
    int Gear(int s) => P[s].Equipped.Sum(i => D(i).Bonus);

    // Level gain. Only a monster KILL may take you to level 10; everything else stops at 9.
    int GainLevel(int s, int n, bool kill)
    {
        var p = P[s]; int before = p.Level;
        p.Level = Math.Min(kill ? 10 : 9, Math.Max(p.Level, p.Level + n));
        return p.Level - before;
    }

    // Combat strength of one hero against the monsters currently in the fight (cb == null: general strength).
    int Strength(int s, MkCombat? cb)
    {
        var p = P[s];
        int v = p.Level + Gear(s);
        if (Has(s, "gnarlkin")) v += 1;
        if (cb != null)
        {
            if (cb.Mons.Any(m => D(m).Undead))
            {
                v += p.Equipped.Sum(i => D(i).UBonus);
                if (Has(s, "gravewarden")) v += 2;
            }
            if (cb.Mons.Any(m => D(m).Sea) && Has(s, "merfolk")) v += 3;
            if (Has(s, "buccaneer") && HasShipEq(s)) v += 2;
            foreach (var g in cb.Fired) if (p.Equipped.Contains(g)) v += D(g).Burst + (Has(s, "engineer") ? 1 : 0);
        }
        if (Has(s, "xenoid")) v += Math.Min(2, p.Equipped.Count(i => D(i).Gadget));
        return v;
    }

    int VsMod(int mon, MkCombat cb)
    {
        var d = D(mon);
        if (d.Vs == "") return 0;
        return Has(cb.Fighter, d.Vs) || (cb.Helper >= 0 && Has(cb.Helper, d.Vs)) ? d.VsN : 0;
    }
    int MonPower(MkCombat cb) =>
        Math.Max(0, cb.Mons.Sum(m => D(m).Lvl + VsMod(m, cb)) + cb.Enh.Sum(e => D(e).Bonus) - cb.MonMinus);
    int HeroPower(MkCombat cb) =>
        Strength(cb.Fighter, cb) + (cb.Helper >= 0 ? Strength(cb.Helper, cb) : 0) + cb.PlBonus;
    bool TieWins(MkCombat cb) => Has(cb.Fighter, "duelist") || (cb.Helper >= 0 && Has(cb.Helper, "duelist"));
    bool Wins(MkCombat cb) { int a = HeroPower(cb), b = MonPower(cb); return a > b || (a == b && TieWins(cb)); }
    int TotalTreasure(MkCombat cb) => cb.Mons.Sum(m => D(m).Tr) + cb.Enh.Sum(e => D(e).N);
    int RunMod(int s)
    {
        int v = P[s].Equipped.Sum(i => D(i).Esc);
        if (Has(s, "wispfolk")) v++;
        if (Has(s, "gnarlkin")) v--;
        if (Has(s, "pilot")) v += 2;
        if (Has(s, "navigator")) v += 2;
        if (Has(s, "wraithborn")) v += 2;
        if (HasShipEq(s) && _ed == "pirates") v += 0;
        return v;
    }

    int Roll(int by)
    {
        _die = _rng.Next(1, 7); _rollSeq++; _rollBy = by; return _die;
    }

    // ================= turn flow =================

    bool FreePhase(int s) => s == _cur && _pend == null && (_tp == Tp.Kick || _tp == Tp.Step2 || _tp == Tp.End);

    // Step 1: kick open the door.
    string? Kick(int s)
    {
        if (s != _cur || _tp != Tp.Kick || _pend != null) return "You can't kick open the door now.";
        int id = DrawDoor();
        if (id < 0) { _tp = Tp.Step2; return null; }
        _face = id; var d = D(id);
        Log($"{Nm(s)} kicks open the door: {d.Name}!");
        switch (d.Kind)
        {
            case MkKind.Monster: _faceNote = "monster"; StartCombat(s, new List<int> { id }); break;
            case MkKind.Curse:
                _faceNote = "curse";
                Log($"A curse! {d.Name}: {MkCards.BadText(d.Bad)}.");
                ApplyBad(s, d.Bad);
                Discard(id); _tp = Tp.Step2; break;
            default:
                _faceNote = "hand"; P[s].Hand.Add(id); _tp = Tp.Step2; break;
        }
        return null;
    }

    // Step 2 (no monster came up): play a monster from hand and fight it.
    string? Trouble(int s, int id)
    {
        if (s != _cur || _tp != Tp.Step2 || _pend != null) return "You can only look for trouble after kicking a non-monster door.";
        if (!P[s].Hand.Contains(id) || D(id).Kind != MkKind.Monster) return "Select a monster card from your hand.";
        P[s].Hand.Remove(id);
        _face = id; _faceNote = "monster";
        Log($"{Nm(s)} looks for trouble and plays {D(id).Name}!");
        StartCombat(s, new List<int> { id });
        return null;
    }

    // Step 2 alternative: loot the room (draw a door card face down into your hand).
    string? Loot(int s)
    {
        if (s != _cur || _tp != Tp.Step2 || _pend != null) return "You can only loot the room after kicking a non-monster door.";
        int id = DrawDoor(); if (id >= 0) P[s].Hand.Add(id);
        Log($"{Nm(s)} loots the room (draws a door card).");
        _tp = Tp.End;
        return null;
    }

    string? EndTurn(int s)
    {
        if (s != _cur || _tp != Tp.End || _pend != null) return "You can't end your turn yet.";
        if (P[s].Hand.Count > HandLimit(s)) { _tp = Tp.Charity; Log($"{Nm(s)} has too many cards and must give some away."); return null; }
        NextTurn();
        return null;
    }

    // Charity: give exactly the excess cards to the lowest-level player(s); if you are the lowest, discard them.
    string? Give(int s, List<int>? cards)
    {
        if (s != _cur || _tp != Tp.Charity || _pend != null) return "Not now.";
        var p = P[s]; int need = p.Hand.Count - HandLimit(s);
        if (need <= 0) { NextTurn(); return null; }
        if (cards == null || cards.Count != need || cards.Distinct().Count() != need || cards.Any(c => !p.Hand.Contains(c)))
            return $"Select exactly {need} card(s) from your hand to give away.";
        DoCharity(s, cards);
        return null;
    }
    void DoCharity(int s, List<int> cards)
    {
        var p = P[s];
        foreach (var c in cards) p.Hand.Remove(c);
        var others = Enumerable.Range(0, 4).Where(i => i != s && P[i].Taken && !P[i].Dead).ToList();
        if (others.Count == 0 || p.Level <= others.Min(i => P[i].Level))
        {
            foreach (var c in cards) Discard(c);
            Log($"{p.Name} is the lowest level and discards {cards.Count} card(s).");
        }
        else
        {
            int min = others.Min(i => P[i].Level);
            var low = others.Where(i => P[i].Level == min).ToList();
            int k = 0;
            foreach (var c in cards) P[low[k++ % low.Count]].Hand.Add(c);
            Log($"{p.Name} gives {cards.Count} card(s) to {string.Join(" & ", low.Select(Nm))} (lowest level).");
        }
        NextTurn();
    }

    void NextTurn()
    {
        var prev = P[_cur];
        prev.Pilfered = prev.DoubleSold = prev.Rerolled = prev.FreeCharge = false;
        foreach (var q in P) q.InkUsed = false;
        _cur = (_cur + 1) % 4; _turnNo++;
        var p = P[_cur];
        p.Fatigue = 0; _botActs = 0; _botCursed = false;
        _face = -1; _faceNote = ""; _cb = null; _tp = Tp.Kick;
        if (p.Dead)
        {
            p.Dead = false; GiveCards(_cur, 4, 4);
            Log($"{p.Name}'s new adventurer arrives with 4 door + 4 treasure cards (level {p.Level}).");
        }
    }

    // ================= combat =================

    void StartCombat(int s, List<int> mons)
    {
        _cb = new MkCombat { Fighter = s, Mons = mons };
        _tp = Tp.Combat;
    }

    bool IsHero(MkCombat cb, int s) => s == cb.Fighter || s == cb.Helper;
    // Anything that changes the fight re-opens the preparation stage (everyone may react again).
    void Reopen(MkCombat cb) { cb.Stage = 0; cb.Passed.Clear(); }

    string? Fight(int s)
    {
        var cb = _cb;
        if (cb == null || _tp != Tp.Combat || _pend != null || s != cb.Fighter || cb.Stage != 0) return "You can't start the fight now.";
        cb.Asked = false; cb.Offers.Clear();
        cb.Stage = 1; cb.Passed.Clear(); cb.WinEnd = Now + _winMs;
        if (cb.Helper >= 0) cb.Passed.Add(cb.Helper);
        Log($"{Nm(s)} readies to fight - anyone may still react!");
        return null;
    }

    string? PassWindow(int s)
    {
        var cb = _cb;
        if (cb == null || cb.Stage != 1 || _pend != null || s == cb.Fighter) return "Nothing to pass on.";
        cb.Passed.Add(s);
        CheckClose();
        return null;
    }

    // The reaction window ends when everybody has passed (or the timer runs out).
    void CheckClose()
    {
        var cb = _cb;
        if (cb == null || cb.Stage != 1) return;
        bool all = Enumerable.Range(0, 4).All(i => i == cb.Fighter || P[i].Dead || !P[i].Taken || cb.Passed.Contains(i));
        if (all || Now >= cb.WinEnd) ResolveCombat();
    }

    string? AskHelp(int s)
    {
        var cb = _cb;
        if (cb == null || s != cb.Fighter || cb.Stage != 0 || cb.Helper >= 0 || cb.Asked) return "You can't ask for help now.";
        cb.Asked = true; cb.AskedOnce = true; cb.Offers.Clear(); cb.Considered.Clear(); cb.AskTicks = 0;
        Log($"{Nm(s)} asks for help!");
        return null;
    }
    string? CancelAsk(int s)
    {
        var cb = _cb;
        if (cb == null || s != cb.Fighter || !cb.Asked) return "Nothing to cancel.";
        cb.Asked = false; cb.Offers.Clear();
        return null;
    }
    string? OfferHelp(int s, int n)
    {
        var cb = _cb;
        if (cb == null || cb.Stage != 0 || !cb.Asked || s == cb.Fighter || P[s].Dead || cb.Helper >= 0) return "There is no call for help right now.";
        n = Math.Clamp(n, 0, TotalTreasure(cb));
        cb.Offers[s] = n; cb.Considered.Add(s);
        Log($"{Nm(s)} offers to help for {n} treasure(s).");
        return null;
    }
    string? AcceptHelp(int s, int seat)
    {
        var cb = _cb;
        if (cb == null || cb.Stage != 0 || s != cb.Fighter || !cb.Offers.TryGetValue(seat, out int n) || P[seat].Dead) return "That offer is gone.";
        cb.Helper = seat; cb.HelperTr = n; cb.Asked = false; cb.Offers.Clear();
        Log($"{Nm(seat)} helps {Nm(s)} and will take {n} treasure(s).");
        return null;
    }

    // All reactions are over: compare strengths.
    void ResolveCombat()
    {
        var cb = _cb!;
        int hp = HeroPower(cb), mp = MonPower(cb);
        Log($"Fight! Heroes {hp} vs monster{(cb.Mons.Count > 1 ? "s" : "")} {mp}.");
        if (hp > mp || (hp == mp && TieWins(cb))) { WinFight(); return; }
        Log("The monster is too strong - run away!");
        cb.Stage = 2; cb.NextAt = Now + _tick;
        foreach (int r in new[] { cb.Fighter, cb.Helper })
        {
            if (r < 0) continue;
            if (cb.AutoEsc.Contains(r)) { Log($"{Nm(r)} escapes automatically!"); continue; }
            for (int mi = 0; mi < cb.Mons.Count; mi++) cb.RunQ.Add(new[] { r, mi });
        }
    }

    // One flee roll per tick (so the roll banner can be shown).
    void RunStep()
    {
        var cb = _cb!;
        if (cb.RunQ.Count == 0) { EndCombat(); return; }
        var q = cb.RunQ[0]; cb.RunQ.RemoveAt(0);
        int r = q[0], mi = q[1];
        if (P[r].Dead) return;
        var mon = D(cb.Mons[mi]);
        int die = Roll(r), tot = die + RunMod(r);
        if (tot < 5 && Has(r, "burrower") && !P[r].Rerolled)
        {
            P[r].Rerolled = true; Log($"{Nm(r)} rolls {die} (total {tot}) and uses the Burrower reroll!");
            die = Roll(r); tot = die + RunMod(r);
        }
        string mod = RunMod(r) != 0 ? " (total " + tot + ")" : "";
        if (tot >= 5) Log($"{Nm(r)} rolls {die}{mod} and escapes {mon.Name}.");
        else
        {
            Log($"{Nm(r)} rolls {die}{mod} - caught by {mon.Name}! Bad Stuff: {MkCards.BadText(mon.Bad)}.");
            ApplyBad(r, mon.Bad);
        }
        cb.NextAt = Now + _tick;
    }

    void WinFight()
    {
        var cb = _cb!; var f = P[cb.Fighter];
        int lv = cb.Mons.Sum(m => D(m).Lvls), tr = TotalTreasure(cb);
        bool undead = cb.Mons.Any(m => D(m).Undead);
        bool plunder = _ed == "pirates" && (HasShipEq(cb.Fighter) || (cb.Helper >= 0 && HasShipEq(cb.Helper)));
        if (plunder) { tr++; cb.Plunder = true; Log("⚓ Plunder! The ship's crew grabs 1 extra treasure."); }
        int gained = GainLevel(cb.Fighter, lv, true);
        Log($"{f.Name} defeats the monster! +{gained} level(s) (now level {f.Level}) and {tr} treasure(s).");
        if (cb.Helper >= 0 && Has(cb.Helper, "wispfolk"))
        {
            int g = GainLevel(cb.Helper, 1, false);
            if (g > 0) Log($"{Nm(cb.Helper)} (Wispfolk) gains a level for helping.");
        }
        int share = cb.Helper >= 0 ? Math.Min(cb.HelperTr, tr) : 0;
        if (cb.Helper >= 0) GiveCards(cb.Helper, 0, share);
        GiveCards(cb.Fighter, 0, tr - share);
        if (share > 0) Log($"{Nm(cb.Helper)} takes {share} treasure(s) as agreed.");
        EndCombat();
        if (f.Level >= 10) { _ph = Ph.Over; _winner = cb.Fighter; Log($"🏆 {f.Name} reaches level 10 by killing a monster and WINS!"); return; }
        if (_ed == "undead" && undead && _grave.Count > 0)
        {
            int picks = Has(cb.Fighter, "gravewarden") ? 2 : 1;
            _pend = new MkPend { Kind = "grave", Seat = cb.Fighter, Left = picks, Deadline = Now + _pendMs };
            Log($"🪦 An Undead fell - {f.Name} may loot {picks} card(s) from the Graveyard.");
        }
    }

    // Monsters and enhancers go to the discard pile; the turn moves on to the free "End" phase.
    void EndCombat()
    {
        var cb = _cb;
        if (cb != null) { foreach (var m in cb.Mons) Discard(m); foreach (var e in cb.Enh) Discard(e); }
        _cb = null; _tp = Tp.End;
    }

    // ================= Bad Stuff / curses / death =================

    // code examples: "lvl:2;item:1", "head", "hand:2", "handall", "class", "sink", "spells", "gadget", "death"
    void ApplyBad(int s, string code)
    {
        var p = P[s];
        foreach (var part in code.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (p.Dead) return;
            var kv = part.Split(':'); int n = kv.Length > 1 && int.TryParse(kv[1], out var q) ? q : 1;
            switch (kv[0])
            {
                case "lvl": LoseLevels(s, n); break;
                case "item": for (int i = 0; i < n; i++) { int id = BestItem(s); if (id < 0) break; LoseCard(s, id); } break;
                case "head": LoseSlot(s, MkSlot.Head); break;
                case "armor": LoseSlot(s, MkSlot.Armor); break;
                case "foot": LoseSlot(s, MkSlot.Foot); break;
                case "hands": LoseSlot(s, MkSlot.Hand); LoseSlot(s, MkSlot.TwoHand); break;
                case "big": if (!LoseSlot(s, MkSlot.Big)) { int c = p.Carried.FirstOrDefault(x => D(x).Slot == MkSlot.Big, -1); if (c >= 0) LoseCard(s, c); } break;
                case "hand":
                    for (int i = 0; i < n && p.Hand.Count > 0; i++)
                    {
                        int id = p.Hand[_rng.Next(p.Hand.Count)]; p.Hand.Remove(id); Discard(id);
                        Log($"{p.Name} discards {D(id).Name}.");
                    }
                    break;
                case "handall": foreach (var id in p.Hand.ToList()) Discard(id); Log($"{p.Name} discards the whole hand ({p.Hand.Count})."); p.Hand.Clear(); break;
                case "class": LoseRole(s, true); break;
                case "race": LoseRole(s, false); break;
                case "sink":
                    {
                        int ship = p.Equipped.Concat(p.Carried).FirstOrDefault(x => D(x).Ship, -1);
                        if (ship < 0) { LoseLevels(s, 1); break; }
                        if (Has(s, "navigator")) { Log($"{p.Name}'s Navigator keeps the ship afloat!"); break; }
                        Log($"🌊 {p.Name}'s {D(ship).Name} SINKS!");
                        LoseCard(s, ship); break;
                    }
                case "spells":
                    {
                        var sp = p.Hand.Where(x => D(x).Kind == MkKind.Spell).ToList();
                        if (sp.Count == 0) { LoseLevels(s, 1); break; }
                        foreach (var x in sp) { p.Hand.Remove(x); Discard(x); }
                        Log($"{p.Name} forgets {sp.Count} spell(s)."); break;
                    }
                case "gadget":
                    {
                        int g = p.Equipped.Concat(p.Carried).Where(x => D(x).Gadget).OrderByDescending(x => D(x).Burst).FirstOrDefault(-1);
                        if (g < 0) { LoseLevels(s, 1); break; }
                        LoseCard(s, g); break;
                    }
                case "death": Die(s); break;
            }
        }
    }

    void LoseLevels(int s, int n)
    {
        var p = P[s]; int before = p.Level;
        p.Level = Math.Max(1, p.Level - n);
        Log($"{p.Name} loses {before - p.Level} level(s) (now level {p.Level}).");
    }
    int BestItem(int s)
    {
        var p = P[s];
        int e = p.Equipped.OrderByDescending(i => D(i).Bonus + D(i).Burst / 2).FirstOrDefault(-1);
        if (e >= 0) return e;
        return p.Carried.OrderByDescending(i => D(i).Gold).FirstOrDefault(-1);
    }
    void LoseCard(int s, int id)
    {
        var p = P[s]; p.Equipped.Remove(id); p.Carried.Remove(id); p.Hand.Remove(id); p.Spent.Remove(id);
        Discard(id); Log($"{p.Name} loses {D(id).Name}.");
    }
    bool LoseSlot(int s, MkSlot slot)
    {
        var id = P[s].Equipped.FirstOrDefault(i => D(i).Slot == slot, -1);
        if (id < 0) return false;
        LoseCard(s, id); return true;
    }
    void LoseRole(int s, bool cls)
    {
        var p = P[s];
        if (cls)
        {
            if (p.Class2 >= 0) { Discard(p.Class2); Log($"{p.Name} loses the {D(p.Class2).Name} class."); p.Class2 = -1; }
            else if (p.Class >= 0) { Discard(p.Class); Log($"{p.Name} loses the {D(p.Class).Name} class."); p.Class = -1; }
        }
        else
        {
            if (p.Race2 >= 0) { Discard(p.Race2); Log($"{p.Name} loses the {D(p.Race2).Name} race."); p.Race2 = -1; }
            else if (p.Race >= 0) { Discard(p.Race); Log($"{p.Name} loses the {D(p.Race).Name} race."); p.Race = -1; }
        }
    }

    // Death: everything except class/race cards (and the level) is lost. The other players loot the corpse
    // ONE card each, highest level first; the rest goes to the discard pile (Graveyard in Undead Uprising).
    void Die(int s)
    {
        var p = P[s];
        Log($"💀 {p.Name} DIES!");
        var pool = new List<int>(); pool.AddRange(p.Hand); pool.AddRange(p.Equipped); pool.AddRange(p.Carried);
        p.Hand.Clear(); p.Equipped.Clear(); p.Carried.Clear(); p.Spent.Clear(); p.Dead = true; p.Fatigue = 0;
        var order = Enumerable.Range(0, 4).Where(i => i != s && P[i].Taken && !P[i].Dead)
            .OrderByDescending(i => P[i].Level).ThenBy(i => (i - s + 4) % 4).ToList();
        if (pool.Count == 0 || order.Count == 0) { foreach (var id in pool) Discard(id, true); return; }
        _pend = new MkPend { Kind = "loot", Seat = order[0], Pool = pool, Pickers = order, Idx = 0, Deadline = Now + _pendMs };
        Log($"Loot the body of {p.Name}: one card each, highest level first.");
    }

    // Take a card from the corpse (loot) or Graveyard.
    string? Pick(int s, int id)
    {
        var pd = _pend;
        if (pd == null || pd.Seat != s) return "It's not your pick.";
        if (pd.Kind == "loot")
        {
            if (!pd.Pool.Remove(id)) return "That card isn't in the pile.";
            P[s].Hand.Add(id); Log($"{Nm(s)} loots {D(id).Name}.");
            pd.Idx++;
            if (pd.Idx >= pd.Pickers.Count || pd.Pool.Count == 0)
            {
                foreach (var x in pd.Pool) Discard(x, true);
                _pend = null;
            }
            else { pd.Seat = pd.Pickers[pd.Idx]; pd.Deadline = Now + _pendMs; }
        }
        else
        {
            if (!_grave.Remove(id)) return "That card isn't in the Graveyard.";
            P[s].Hand.Add(id); Log($"🪦 {Nm(s)} takes {D(id).Name} from the Graveyard.");
            pd.Left--;
            if (pd.Left <= 0 || _grave.Count == 0) _pend = null; else pd.Deadline = Now + _pendMs;
        }
        return null;
    }
    string? SkipPick(int s)
    {
        var pd = _pend;
        if (pd == null || pd.Seat != s || pd.Kind != "grave") return "You can't skip that.";
        _pend = null; return null;
    }
    // Bots (and humans who time out) pick the most valuable card.
    void AutoPick()
    {
        var pd = _pend; if (pd == null) return;
        var pool = pd.Kind == "loot" ? pd.Pool : _grave;
        if (pool.Count == 0) { _pend = null; return; }
        int best = pool.OrderByDescending(i => CardValue(pd.Seat, i)).First();
        Pick(pd.Seat, best);
    }

    // ================= playing cards =================

    // Validates (dry == true: validate only) and performs playing one card.
    string? Play(int s, int id, int target, int with, bool dry)
    {
        if (_ph != Ph.Play || id < 0 || id >= _defs.Count) return "Invalid card.";
        var p = P[s];
        if (p.Dead) return "You are dead until your next turn.";
        if (_pend != null) return "Resolve the pending choice first.";
        bool inHand = p.Hand.Contains(id), inCar = p.Carried.Contains(id);
        if (!inHand && !inCar) return "You don't hold that card.";
        var d = D(id); var cb = _cb;
        bool combat = _tp == Tp.Combat && cb != null;
        bool open = combat && cb!.Stage != 2;
        bool free = FreePhase(s);
        if (inCar && d.Kind != MkKind.Item) return "That card can't be played from the table.";
        switch (d.Kind)
        {
            case MkKind.Monster: return "Monsters are played with 'Look for trouble' (or a Wandering-monster card).";
            case MkKind.Item:
                if (!free) return combat ? "You can't change gear in the middle of a fight." : "You can only change gear during your own turn.";
                return DoEquip(s, id, dry);
            case MkKind.Class: case MkKind.Race: case MkKind.Super:
                if (!free) return combat ? "You can't change class or race in a fight." : "Only during your own turn.";
                return DoRole(s, id, dry);
            case MkKind.LevelUp:
                if (combat && cb!.Stage == 2) return "Not while running away.";
                if (p.Level >= 9) return "That would be your winning level - you must kill a monster for that.";
                if (!dry) { p.Hand.Remove(id); Discard(id); GainLevel(s, 1, false); Log($"{p.Name} plays {d.Name} and goes up a level (level {p.Level})."); }
                return null;
            case MkKind.Enhancer:
                if (!open) return "Enhancers can only be played during a fight.";
                if (!dry)
                {
                    p.Hand.Remove(id); cb!.Enh.Add(id); cb.Chips.Add($"{d.Em} {d.Name} {d.Bonus:+0;-0} ({p.Name})");
                    Log($"{p.Name} plays {d.Name} on the monster ({d.Bonus:+0;-0}).");
                    Reopen(cb);
                }
                return null;
            case MkKind.Wander:
                if (!open) return "Only during a fight.";
                if (dry) return p.Hand.Any(h => D(h).Kind == MkKind.Monster) ? null : "You need a monster in hand to add.";
                if (with < 0 || !p.Hand.Contains(with) || D(with).Kind != MkKind.Monster) return "Pick a monster card from your hand to add.";
                p.Hand.Remove(id); p.Hand.Remove(with); Discard(id);
                cb!.Mons.Add(with); cb.Chips.Add($"{d.Em} {D(with).Name} joins ({p.Name})");
                Log($"{p.Name} adds {D(with).Name} to the fight!");
                Reopen(cb);
                return null;
            case MkKind.OneShot: return PlayOneShot(s, id, d, dry);
            case MkKind.Spell: return CastSpell(s, id, d, dry);
            case MkKind.Curse:
                if (_tp == Tp.Charity || (combat && cb!.Stage == 2)) return "Not right now.";
                if (dry) return null;
                if (target < 0 || target > 3 || target == s || !P[target].Taken || P[target].Dead) return "Pick another living player to curse.";
                p.Hand.Remove(id); Discard(id);
                Log($"😈 {p.Name} curses {Nm(target)} with {d.Name}: {MkCards.BadText(d.Bad)}.");
                ApplyBad(target, d.Bad);
                return null;
        }
        return "Can't play that.";
    }

    string? PlayOneShot(int s, int id, MkDef d, bool dry)
    {
        var p = P[s]; var cb = _cb;
        bool combat = _tp == Tp.Combat && cb != null, open = combat && cb!.Stage != 2;
        switch (d.Fx)
        {
            case "draw":
                if (combat && cb!.Stage == 2) return "Not while running away.";
                if (!dry) { p.Hand.Remove(id); Discard(id); GiveCards(s, 0, d.N); Log($"{p.Name} uses {d.Name} and draws {d.N} treasures."); }
                return null;
            case "recharge":
                if (p.Spent.Count == 0) return "None of your gadgets needs a charge.";
                if (combat && cb!.Stage == 2) return "Not while running away.";
                if (!dry) { p.Hand.Remove(id); Discard(id); p.Spent.Clear(); Log($"{p.Name} recharges all gadgets with {d.Name}."); }
                return null;
        }
        if (!open) return "That can only be used during a fight.";
        if (!IsHero(cb!, s)) return "Only the fighter or the helper can use that.";
        if (dry) return null;
        bool und = cb!.Mons.Any(m => D(m).Undead);
        p.Hand.Remove(id); Discard(id);
        if (d.Fx == "escape") { cb.AutoEsc.Add(s); cb.Chips.Add($"{d.Em} {d.Name}: {p.Name} will escape ({p.Name})"); Log($"{p.Name} uses {d.Name}: automatic escape!"); }
        else if (d.Fx == "monster") { int v = d.N + (und ? d.UBonus : 0); cb.MonMinus += v; cb.Chips.Add($"{d.Em} {d.Name} monster -{v} ({p.Name})"); Log($"{p.Name} plays {d.Name}: monster -{v}."); }
        else { int v = d.Bonus + (und ? d.UBonus : 0); cb.PlBonus += v; cb.Chips.Add($"{d.Em} {d.Name} +{v} ({p.Name})"); Log($"{p.Name} plays {d.Name}: +{v}."); }
        Reopen(cb);
        return null;
    }

    int SpellCost(int s, MkDef d)
    {
        int c = d.Cost;
        if (Has(s, "magus")) c--;
        if (P[s].Carried.Any(x => D(x).Fx == "tome")) c--;
        if (Has(s, "inkling") && !P[s].InkUsed) c = 0;
        return Math.Max(0, c);
    }
    // Spells stay in hand; each hero may cast ONE per fight. Casting adds hand-size fatigue (lower hand limit
    // until your next turn), so you end up giving more cards away in Charity.
    string? CastSpell(int s, int id, MkDef d, bool dry)
    {
        var p = P[s]; var cb = _cb;
        if (!(_tp == Tp.Combat && cb != null && cb.Stage != 2)) return "Spells can only be cast during a fight.";
        if (!IsHero(cb, s)) return "Only the fighter or the helper can cast.";
        if (cb.Cast.Contains(s)) return "You already cast a spell in this fight.";
        if (dry) return null;
        int cost = SpellCost(s, d), bonus = Has(s, "magus") ? 1 : 0;
        if (Has(s, "inkling")) p.InkUsed = true;
        p.Fatigue += cost; cb.Cast.Add(s);
        switch (d.Fx)
        {
            case "bonus": cb.PlBonus += d.N + bonus; cb.Chips.Add($"{d.Em} {d.Name} +{d.N + bonus} ({p.Name})"); break;
            case "shrink": cb.MonMinus += d.N + bonus; cb.Chips.Add($"{d.Em} {d.Name} monster -{d.N + bonus} ({p.Name})"); break;
            case "escape": cb.AutoEsc.Add(s); cb.Chips.Add($"{d.Em} {d.Name}: {p.Name} will escape"); break;
        }
        Log($"✨ {p.Name} casts {d.Name} (hand size -{cost} until next turn).");
        Reopen(cb);
        return null;
    }

    // Equipment slot rules: headgear 1, armor 1, footgear 1, hands 2 (two-handed = both), Big 1 (Stoutlings: any number).
    string? EquipCheck(int s, int id, out List<int> disp)
    {
        var d = D(id); var p = P[s]; disp = new List<int>();
        if (d.Req != "" && !Has(s, d.Req)) return $"Only a {d.Req[..1].ToUpper() + d.Req[1..]} can use the {d.Name}.";
        int Units(int x) => D(x).Slot == MkSlot.TwoHand ? 2 : 1;
        switch (d.Slot)
        {
            case MkSlot.Head: case MkSlot.Armor: case MkSlot.Foot:
                disp.AddRange(p.Equipped.Where(x => D(x).Slot == d.Slot)); break;
            case MkSlot.Big:
                if (!Has(s, "stoutling")) disp.AddRange(p.Equipped.Where(x => D(x).Slot == MkSlot.Big)); break;
            case MkSlot.TwoHand:
                disp.AddRange(p.Equipped.Where(x => D(x).Slot == MkSlot.Hand || D(x).Slot == MkSlot.TwoHand)); break;
            case MkSlot.Hand:
                {
                    var hands = p.Equipped.Where(x => D(x).Slot == MkSlot.Hand || D(x).Slot == MkSlot.TwoHand).ToList();
                    if (hands.Sum(Units) + 1 > 2)
                    {
                        var two = hands.Where(x => D(x).Slot == MkSlot.TwoHand).ToList();
                        if (two.Count > 0) disp.AddRange(two);
                        else disp.Add(hands.OrderBy(x => D(x).Bonus).First());
                    }
                    break;
                }
            default: return "That's a trinket - it can only be sold.";
        }
        return null;
    }

    string? DoEquip(int s, int id, bool dry)
    {
        var p = P[s]; var d = D(id);
        if (p.Equipped.Contains(id)) return "Already equipped.";
        var err = EquipCheck(s, id, out var disp);
        if (err != null) return err;
        if (dry) return null;
        p.Hand.Remove(id); p.Carried.Remove(id);
        foreach (var x in disp) { p.Equipped.Remove(x); p.Carried.Add(x); }
        p.Equipped.Add(id);
        Log($"{p.Name} equips {d.Name}{(disp.Count > 0 ? " (puts " + string.Join(", ", disp.Select(x => D(x).Name)) + " in the pack)" : "")}.");
        return null;
    }

    string? DoRole(int s, int id, bool dry)
    {
        var p = P[s]; var d = D(id);
        if (d.Kind == MkKind.Super)
        {
            bool cls = d.Fx == "class";
            if ((cls ? p.SupC : p.SupR) >= 0) return "You already have that card in play.";
            if (!dry) { p.Hand.Remove(id); if (cls) p.SupC = id; else p.SupR = id; Log($"{p.Name} plays {d.Name} (a second {(cls ? "class" : "race")} is allowed)."); }
            return null;
        }
        if (Has(s, d.Key)) return $"You already are a {d.Name}.";
        if (dry) return null;
        p.Hand.Remove(id);
        if (d.Kind == MkKind.Class)
        {
            if (p.Class < 0) p.Class = id;
            else if (p.SupC >= 0 && p.Class2 < 0) p.Class2 = id;
            else { Discard(p.Class); p.Class = id; }
        }
        else
        {
            if (p.Race < 0) p.Race = id;
            else if (p.SupR >= 0 && p.Race2 < 0) p.Race2 = id;
            else { Discard(p.Race); p.Race = id; }
        }
        Log($"{p.Name} becomes a {d.Name}.");
        return null;
    }

    string? Unequip(int s, int id)
    {
        if (!FreePhase(s)) return "You can only change gear during your own turn, outside fights.";
        var p = P[s];
        if (!p.Equipped.Remove(id)) return "That isn't equipped.";
        p.Carried.Add(id);
        return null;
    }

    // Sell cards for gold: 1000+ gold = go up one level (never to level 10). Burrowers sell their best card double once a turn.
    string? Sell(int s, List<int>? ids)
    {
        if (!FreePhase(s)) return "You can only sell during your own turn, outside fights.";
        var p = P[s];
        if (ids == null || ids.Count == 0 || ids.Distinct().Count() != ids.Count) return "Select the cards to sell.";
        if (p.Level >= 9) return "You can't sell your way to level 10.";
        int total = 0, best = 0;
        foreach (var id in ids)
        {
            if (id < 0 || id >= _defs.Count || !(p.Hand.Contains(id) || p.Carried.Contains(id) || p.Equipped.Contains(id))) return "You don't hold one of those cards.";
            int g = D(id).Gold; if (g <= 0) return $"{D(id).Name} has no sale value.";
            total += g; best = Math.Max(best, g);
        }
        bool dbl = Has(s, "burrower") && !p.DoubleSold;
        if (dbl) total += best;
        if (total < 1000) return $"You need 1000 gold to buy a level (selected: {total}).";
        foreach (var id in ids) { p.Hand.Remove(id); p.Carried.Remove(id); p.Equipped.Remove(id); p.Spent.Remove(id); Discard(id); }
        if (dbl) p.DoubleSold = true;
        GainLevel(s, 1, false);
        Log($"{p.Name} sells {ids.Count} card(s) for {total} gold and goes up to level {p.Level}!");
        return null;
    }

    // Class / gadget abilities: salve, lull (combat), fire / recharge (gadgets), pilfer (thief).
    string? Ability(int s, string a, int card, int gadget, int target)
    {
        var p = P[s]; var cb = _cb;
        if (p.Dead || _pend != null) return "Not now.";
        bool open = _tp == Tp.Combat && cb != null && cb.Stage != 2;
        switch (a)
        {
            case "salve":
                if (!open || !Has(s, "mender") || !IsHero(cb!, s)) return "Salve: a Mender in the fight, before it is resolved.";
                if (cb!.Salve.GetValueOrDefault(s) >= 2) return "You already used Salve twice this fight.";
                if (!p.Hand.Contains(card)) return "Select a card from your hand to discard.";
                p.Hand.Remove(card); Discard(card); cb.Salve[s] = cb.Salve.GetValueOrDefault(s) + 1;
                cb.PlBonus += 2; cb.Chips.Add($"✨ Salve +2 ({p.Name})"); Log($"{p.Name} uses Salve: +2.");
                Reopen(cb); return null;
            case "lull":
                if (!open || !Has(s, "minstrel")) return "Lullaby: a Minstrel during a fight.";
                if (cb!.Lull.GetValueOrDefault(s) >= 2) return "You already used Lullaby twice this fight.";
                if (!p.Hand.Contains(card)) return "Select a card from your hand to discard.";
                p.Hand.Remove(card); Discard(card); cb.Lull[s] = cb.Lull.GetValueOrDefault(s) + 1;
                cb.MonMinus += 2; cb.Chips.Add($"🎻 Lullaby monster -2 ({p.Name})"); Log($"{p.Name} sings a Lullaby: monster -2.");
                Reopen(cb); return null;
            case "fire":
                if (!open || !IsHero(cb!, s)) return "Fire a gadget during a fight (fighter or helper).";
                if (!p.Equipped.Contains(gadget) || !D(gadget).Gadget) return "Select an equipped gadget.";
                if (p.Spent.Contains(gadget)) return "That gadget has no power - recharge it first.";
                if (cb!.Fired.Contains(gadget)) return "Already fired this fight.";
                cb.Fired.Add(gadget); p.Spent.Add(gadget);
                { int v = D(gadget).Burst + (Has(s, "engineer") ? 1 : 0); cb.Chips.Add($"⚡ {D(gadget).Name} +{v} ({p.Name})"); Log($"⚡ {p.Name} fires the {D(gadget).Name}: +{v}!"); }
                Reopen(cb); return null;
            case "recharge":
                if (_tp == Tp.Combat && cb != null && cb.Stage == 2) return "Not while running away.";
                if (!(p.Equipped.Contains(gadget) || p.Carried.Contains(gadget)) || !D(gadget).Gadget) return "Select one of your gadgets.";
                if (!p.Spent.Contains(gadget)) return "That gadget is already charged.";
                if (Has(s, "engineer") && !p.FreeCharge)     // Engineers recharge one gadget per turn for free
                {
                    p.FreeCharge = true; p.Spent.Remove(gadget);
                    Log($"🔋 {p.Name} (Engineer) recharges the {D(gadget).Name} for free.");
                    return null;
                }
                if (!p.Hand.Contains(card)) return "Select a card from your hand to discard as a power cell.";
                p.Hand.Remove(card); Discard(card); p.Spent.Remove(gadget);
                Log($"🔋 {p.Name} discards a card to recharge the {D(gadget).Name}.");
                return null;
            case "pilfer":
                if (!FreePhase(s) || !Has(s, "pickpocket")) return "Pilfer: a Pickpocket on their own turn, outside fights.";
                if (p.Pilfered) return "You already pilfered this turn.";
                if (!p.Hand.Contains(card)) return "Select a card from your hand to discard.";
                if (target < 0 || target > 3 || target == s || P[target].Dead || P[target].Carried.Count == 0) return "Pick a player who carries unused items.";
                p.Hand.Remove(card); Discard(card); p.Pilfered = true;
                {
                    int die = Roll(s);
                    if (die >= 4)
                    {
                        var t = P[target]; int stolen = t.Carried[_rng.Next(t.Carried.Count)];
                        t.Carried.Remove(stolen); t.Spent.Remove(stolen); p.Hand.Add(stolen);
                        Log($"🧤 {p.Name} rolls {die} and pilfers {D(stolen).Name} from {t.Name}!");
                    }
                    else { Log($"🧤 {p.Name} rolls {die} - caught pilfering!"); LoseLevels(s, 1); }
                }
                return null;
        }
        return "Unknown ability.";
    }

    // ================= Tick: bots and timers =================

    // Runs every period under the lock. Returns true if the state changed (so we broadcast).
    // Each call performs at most ONE bot action, which keeps the game readable and prevents runaway loops.
    bool Tick()
    {
        if (_ph != Ph.Play) return false;
        long now = Now;
        if (_pend != null)
        {
            // bots pick at once; humans get a generous timeout so the table can never deadlock
            if (P[_pend.Seat].Bot || now > _pend.Deadline) { AutoPick(); return true; }
            return false;
        }
        if (_tp == Tp.Combat && _cb != null) return CombatTick(now);
        var c = P[_cur];
        if (_tp == Tp.End && c.Dead) { NextTurn(); return true; }   // the current player died: turn over
        if (!c.Bot) return false;
        return BotTurn();
    }

    bool CombatTick(long now)
    {
        var cb = _cb!;
        if (cb.Stage == 2) { if (now >= cb.NextAt) { RunStep(); return true; } return false; }
        if (cb.Stage == 1)
        {
            // Reaction window: each bot (one per tick) interferes or passes; then the window closes.
            for (int b = 0; b < 4; b++)
                if (b != cb.Fighter && P[b].Bot && !P[b].Dead && !cb.Passed.Contains(b)) { BotWindow(b, cb); CheckClose(); return true; }
            CheckClose();
            return true;
        }
        // Stage 0: the fighter prepares. Bots answer calls for help, bot fighters play their cards.
        if (cb.Asked)
            for (int b = 0; b < 4; b++)
                if (b != cb.Fighter && P[b].Bot && !P[b].Dead && !cb.Considered.Contains(b)) { BotMaybeOffer(b, cb); return true; }
        if (P[cb.Fighter].Bot) return BotFighter(cb);
        return false;
    }

    // ================= bots =================

    // How much a card is worth to keep (used for discarding, charity and looting choices).
    int CardValue(int s, int id)
    {
        var d = D(id);
        return d.Kind switch
        {
            MkKind.LevelUp => 1000,
            MkKind.Class or MkKind.Race or MkKind.Super => 300,
            MkKind.Item => d.Slot == MkSlot.None ? d.Gold / 10 : d.Bonus * 100 + d.Burst * 30 + d.Gold / 10 + (d.Ship ? 40 : 0),
            MkKind.OneShot => d.Fx == "draw" ? 90 : d.Bonus * 35 + d.N * 35 + 20,
            MkKind.Spell => 150,
            MkKind.Monster => d.Lvl * 14,
            MkKind.Curse => 70,
            MkKind.Enhancer => 45,
            _ => 25
        };
    }

    // Value of equipping `id` (>0 = improves our strength; -1 = impossible).
    int EquipGain(int s, int id)
    {
        var d = D(id);
        if (d.Slot == MkSlot.None || EquipCheck(s, id, out var disp) != null) return -1;
        int V(int x) => D(x).Bonus + D(x).Burst / 2 + (D(x).Esc > 0 ? 1 : 0);
        return V(id) - disp.Sum(V);
    }

    // One preparation action for a bot (play roles, level-ups, gear, sell, curses...). False = nothing left to do.
    bool BotPrep(int s)
    {
        var p = P[s];
        // roles: fill empty class/race slots; Twin Calling / Blended Blood only if we hold a second card to use
        foreach (var id in p.Hand.ToList())
        {
            var d = D(id);
            if (d.Kind == MkKind.Class && (p.Class < 0 || (p.SupC >= 0 && p.Class2 < 0)) && Play(s, id, -1, -1, true) == null) { Play(s, id, -1, -1, false); return true; }
            if (d.Kind == MkKind.Race && (p.Race < 0 || (p.SupR >= 0 && p.Race2 < 0)) && Play(s, id, -1, -1, true) == null) { Play(s, id, -1, -1, false); return true; }
            if (d.Kind == MkKind.Super && p.Hand.Any(x => x != id && D(x).Kind == (d.Fx == "class" ? MkKind.Class : MkKind.Race) && !Has(s, D(x).Key)) && Play(s, id, -1, -1, true) == null) { Play(s, id, -1, -1, false); return true; }
            if (d.Kind == MkKind.LevelUp && p.Level < 9) { Play(s, id, -1, -1, false); return true; }
            if (d.Kind == MkKind.OneShot && (d.Fx == "draw") && Play(s, id, -1, -1, true) == null) { Play(s, id, -1, -1, false); return true; }
        }
        // gear: equip anything that improves strength
        foreach (var id in p.Hand.Concat(p.Carried).ToList())
            if (D(id).Kind == MkKind.Item && EquipGain(s, id) > 0) { Play(s, id, -1, -1, false); return true; }
        // recharge a spent gadget with a junk card
        foreach (var g in p.Spent.ToList())
        {
            var junk = p.Hand.Where(i => CardValue(s, i) < 90).OrderBy(i => CardValue(s, i)).FirstOrDefault(-1);
            bool free = Has(s, "engineer") && !p.FreeCharge;
            if (p.Equipped.Contains(g) && (junk >= 0 || free)) { Ability(s, "recharge", junk, g, -1); return true; }
        }
        // sell for a level
        var sell = BotSellSet(s);
        if (sell != null) { Sell(s, sell); return true; }
        // pilfer / curse the leader
        if (Has(s, "pickpocket") && !p.Pilfered && p.Level >= 3)
        {
            var junk = p.Hand.Where(i => CardValue(s, i) < 60).OrderBy(i => CardValue(s, i)).FirstOrDefault(-1);
            int tgt = Enumerable.Range(0, 4).Where(i => i != s && !P[i].Dead && P[i].Carried.Count > 0).OrderByDescending(i => P[i].Level).FirstOrDefault(-1);
            if (junk >= 0 && tgt >= 0) { Ability(s, "pilfer", junk, -1, tgt); return true; }
        }
        if (!_botCursed)
        {
            var cur = p.Hand.FirstOrDefault(i => D(i).Kind == MkKind.Curse, -1);
            int tgt = Enumerable.Range(0, 4).Where(i => i != s && P[i].Taken && !P[i].Dead).OrderByDescending(i => P[i].Level).FirstOrDefault(-1);
            if (cur >= 0 && tgt >= 0 && P[tgt].Level >= 2) { _botCursed = true; Play(s, cur, tgt, -1, false); return true; }
        }
        return false;
    }

    // Choose cards to sell: unequipped, least valuable first, until 1000 gold is reached (then drop surplus cards).
    List<int>? BotSellSet(int s)
    {
        var p = P[s];
        if (p.Level >= 9) return null;
        bool dbl = Has(s, "burrower") && !p.DoubleSold;
        int Total(List<int> l) => l.Sum(i => D(i).Gold) + (dbl && l.Count > 0 ? l.Max(i => D(i).Gold) : 0);
        var cands = p.Hand.Concat(p.Carried).Where(i => D(i).Gold > 0 && D(i).Kind != MkKind.Spell && D(i).Fx != "tome")
            .OrderBy(i => CardValue(s, i)).ThenByDescending(i => D(i).Gold).ToList();
        var set = new List<int>();
        foreach (var c in cands) { if (Total(set) >= 1000) break; set.Add(c); }
        if (Total(set) < 1000 || set.Count > 6) return null;
        foreach (var c in set.OrderByDescending(i => CardValue(s, i)).ToList())
        {
            var t = set.Where(x => x != c).ToList();
            if (t.Count > 0 && Total(t) >= 1000) set = t;
        }
        // do not throw away good one-shots / big-value cards for a level unless it is cheap
        return set.Sum(i => CardValue(s, i)) <= 400 ? set : null;
    }

    int BotPickTrouble(int s)
    {
        var p = P[s]; int str = Strength(s, null);
        int bonus = Math.Min(3, p.Hand.Where(i => D(i).Kind == MkKind.OneShot && D(i).Fx == "").Sum(i => D(i).Bonus));
        int need = p.Level >= 8 ? 1 : 2;
        return p.Hand.Where(i => D(i).Kind == MkKind.Monster && str + bonus - D(i).Lvl >= need)
            .OrderByDescending(i => D(i).Lvl).FirstOrDefault(-1);
    }

    bool BotTurn()
    {
        int s = _cur; _botActs++;
        bool force = _botActs > 40;      // per-turn action cap: after this the bot just moves on
        switch (_tp)
        {
            case Tp.Kick:
                if (!force && BotPrep(s)) return true;
                Kick(s); return true;
            case Tp.Step2:
                {
                    if (!force && BotPrep(s)) return true;
                    int m = force ? -1 : BotPickTrouble(s);
                    if (m >= 0) Trouble(s, m); else Loot(s);
                    return true;
                }
            case Tp.End:
                if (!force && BotPrep(s)) return true;
                EndTurn(s); return true;
            case Tp.Charity:
                {
                    var p = P[s]; int need = p.Hand.Count - HandLimit(s);
                    if (need <= 0) { NextTurn(); return true; }
                    var give = p.Hand.OrderBy(i => CardValue(s, i)).Take(need).ToList();
                    DoCharity(s, give); return true;
                }
        }
        return false;
    }

    // A bot decides whether to help the fighter (only if its help turns a loss into a win).
    void BotMaybeOffer(int b, MkCombat cb)
    {
        cb.Considered.Add(b);
        if (cb.Helper >= 0 || P[b].Dead || Wins(cb)) return;
        cb.Helper = b; bool ok = Wins(cb); cb.Helper = -1;
        if (!ok) return;
        int lv = cb.Mons.Sum(m => D(m).Lvls);
        int T = TotalTreasure(cb);
        int n = T <= 0 ? 0 : Math.Max(1, (T + 1) / 2);
        if (P[cb.Fighter].Level + lv >= 10) return;           // never hand a rival the winning kill
        cb.Offers[b] = Math.Min(n, T);
        Log($"{Nm(b)} offers to help for {cb.Offers[b]} treasure(s).");
    }

    // Reaction window for a bot that is not the fighter: interfere against a threatening winner, or pass.
    void BotWindow(int b, MkCombat cb)
    {
        int n = cb.BotActs.GetValueOrDefault(b);
        cb.BotActs[b] = n + 1;
        var f = P[cb.Fighter];
        if (n < 2 && b != cb.Helper && Wins(cb))
        {
            int lv = cb.Mons.Sum(m => D(m).Lvls);
            bool threat = f.Level + lv >= 10 || f.Level >= 7 || _rng.Next(4) == 0;
            if (threat)
            {
                int hp = HeroPower(cb), mp = MonPower(cb);
                foreach (var id in P[b].Hand.Where(i => D(i).Kind == MkKind.Enhancer && D(i).Bonus > 0).OrderBy(i => D(i).Bonus))
                {
                    int after = mp + D(id).Bonus;
                    if (hp < after || (hp == after && !TieWins(cb))) { Play(b, id, -1, -1, false); return; }
                }
                foreach (var w in P[b].Hand.Where(i => D(i).Kind == MkKind.Wander))
                    foreach (var m in P[b].Hand.Where(i => D(i).Kind == MkKind.Monster).OrderByDescending(i => D(i).Lvl))
                    {
                        int after = mp + D(m).Lvl;
                        if (hp < after || (hp == after && !TieWins(cb))) { Play(b, w, -1, m, false); return; }
                    }
            }
        }
        cb.Passed.Add(b);
    }

    // The bot fighter: use boosts when they can turn the fight, ask for help, then fight.
    bool BotFighter(MkCombat cb)
    {
        int f = cb.Fighter, n = cb.BotActs.GetValueOrDefault(f);
        cb.BotActs[f] = n + 1;
        if (n >= 30 || Wins(cb)) { Fight(f); return true; }
        if (cb.Asked)
        {
            cb.AskTicks++;
            var others = Enumerable.Range(0, 4).Where(i => i != f && !P[i].Dead && P[i].Taken).ToList();
            bool seen = others.All(i => cb.Considered.Contains(i));
            // humans get ~10 s to answer a call for help; bots-only tables decide within a few ticks
            if (!seen && cb.AskTicks < (others.Any(i => !P[i].Bot) ? 14 : 5)) return false;
            foreach (var kv in cb.Offers.OrderBy(k => k.Value))
            {
                cb.Helper = kv.Key; bool ok = Wins(cb); cb.Helper = -1;
                if (ok) { AcceptHelp(f, kv.Key); return true; }
            }
            cb.Asked = false; cb.Offers.Clear(); return true;
        }
        if (cb.Helper < 0 && !cb.AskedOnce) { AskHelp(f); return true; }
        if (BotBoost(f, cb)) return true;
        Fight(f); return true;
    }

    // Play one boost card / ability if the total available boosts can actually win; otherwise try an escape card.
    bool BotBoost(int s, MkCombat cb)
    {
        var p = P[s]; bool und = cb.Mons.Any(m => D(m).Undead);
        var opts = new List<(int val, Func<string?> act)>();
        foreach (var g in p.Equipped.Where(i => D(i).Gadget && !p.Spent.Contains(i) && !cb.Fired.Contains(i)).ToList())
            opts.Add((D(g).Burst + (Has(s, "engineer") ? 1 : 0), () => Ability(s, "fire", -1, g, -1)));
        foreach (var i in p.Hand.Where(x => D(x).Kind == MkKind.OneShot).ToList())
        {
            var d = D(i);
            if (d.Fx == "") opts.Add((d.Bonus + (und ? d.UBonus : 0), () => Play(s, i, -1, -1, false)));
            else if (d.Fx == "monster") opts.Add((d.N + (und ? d.UBonus : 0), () => Play(s, i, -1, -1, false)));
        }
        if (!cb.Cast.Contains(s))
            foreach (var i in p.Hand.Where(x => D(x).Kind == MkKind.Spell && (D(x).Fx == "bonus" || D(x).Fx == "shrink")).ToList())
            {
                var d = D(i);
                if (p.Hand.Count - 1 - SpellCost(s, d) < 2 && SpellCost(s, d) > 1) continue;     // too tiring
                opts.Add((d.N + (Has(s, "magus") ? 1 : 0), () => Play(s, i, -1, -1, false)));
            }
        var junk = p.Hand.Where(i => CardValue(s, i) < 90).OrderBy(i => CardValue(s, i)).ToList();
        if (Has(s, "mender") && cb.Salve.GetValueOrDefault(s) < 2 && junk.Count > 0) { int j = junk[0]; opts.Add((2, () => Ability(s, "salve", j, -1, -1))); }
        if (Has(s, "minstrel") && cb.Lull.GetValueOrDefault(s) < 2 && junk.Count > 0) { int j = junk[0]; opts.Add((2, () => Ability(s, "lull", j, -1, -1))); }

        int need = MonPower(cb) - HeroPower(cb) + (TieWins(cb) ? 0 : 1);
        if (need > 0 && opts.Sum(o => o.val) >= need)
        {
            var enough = opts.Where(o => o.val >= need).OrderBy(o => o.val).ToList();
            var pick = enough.Count > 0 ? enough[0] : opts.OrderByDescending(o => o.val).First();
            pick.act();
            return true;
        }
        // cannot win: use an escape card so the run-away is free
        if (need > 0 && !cb.AutoEsc.Contains(s))
        {
            var esc = p.Hand.FirstOrDefault(i => D(i).Kind == MkKind.OneShot && D(i).Fx == "escape", -1);
            if (esc >= 0) { Play(s, esc, -1, -1, false); return true; }
            var sp = p.Hand.FirstOrDefault(i => D(i).Kind == MkKind.Spell && D(i).Fx == "escape", -1);
            if (sp >= 0 && !cb.Cast.Contains(s)) { Play(s, sp, -1, -1, false); return true; }
        }
        return false;
    }

    // ================= per-viewer snapshot =================

    // Everything one viewer may see: own hand in full, others' hands as counts, public gear and combat state.
    byte[] Snapshot(int v)
    {
        var me = v < 4 ? P[v] : null;
        long now = Now;
        var cb = _cb;
        object? cbo = null;
        if (cb != null)
        {
            int tr = TotalTreasure(cb) + (_ed == "pirates" && (HasShipEq(cb.Fighter) || (cb.Helper >= 0 && HasShipEq(cb.Helper))) ? 1 : 0);
            cbo = new
            {
                fighter = cb.Fighter, helper = cb.Helper, mons = cb.Mons, enh = cb.Enh, stage = cb.Stage,
                passed = cb.Passed.ToArray(), asked = cb.Asked,
                offers = cb.Offers.Select(k => new { s = k.Key, n = k.Value }),
                hp = HeroPower(cb), mp = MonPower(cb),
                fs = Strength(cb.Fighter, cb), hs = cb.Helper >= 0 ? Strength(cb.Helper, cb) : 0, pb = cb.PlBonus, mm = cb.MonMinus,
                monLv = cb.Mons.Select(m => D(m).Lvl + VsMod(m, cb)),
                enhB = cb.Enh.Sum(e => D(e).Bonus),
                win = Wins(cb), tr, helperTr = cb.HelperTr, chips = cb.Chips,
                plunder = _ed == "pirates" && (HasShipEq(cb.Fighter) || (cb.Helper >= 0 && HasShipEq(cb.Helper))),
                autoEsc = cb.AutoEsc.ToArray(), fired = cb.Fired.ToArray(), cast = cb.Cast.ToArray(),
                lv = cb.Mons.Sum(m => D(m).Lvls),
                winLeft = cb.Stage == 1 ? (int)Math.Max(0, (cb.WinEnd - now) / 1000) : 0
            };
        }
        object? pend = _pend == null ? null : new { kind = _pend.Kind, seat = _pend.Seat, pool = _pend.Kind == "loot" ? _pend.Pool : _grave, left = _pend.Left, dead = _pend.Kind == "loot" ? _pend.Pickers.Count : 0 };

        object? can = null; int[]? playable = null; int need = 0;
        if (me != null)
        {
            bool mine = v == _cur && _pend == null && _ph == Ph.Play;
            bool freeP = mine && (_tp == Tp.Kick || _tp == Tp.Step2 || _tp == Tp.End);
            bool alive = !me.Dead && _pend == null && _ph == Ph.Play;
            bool open = cb != null && cb.Stage != 2 && alive;
            bool hero = cb != null && IsHero(cb, v);
            need = mine && _tp == Tp.Charity ? Math.Max(0, me.Hand.Count - HandLimit(v)) : 0;
            can = new
            {
                kick = mine && _tp == Tp.Kick,
                trouble = mine && _tp == Tp.Step2 && me.Hand.Any(h => D(h).Kind == MkKind.Monster),
                loot = mine && _tp == Tp.Step2,
                end = mine && _tp == Tp.End,
                sell = freeP && me.Level < 9,
                fight = alive && cb != null && cb.Stage == 0 && v == cb.Fighter,
                pass = alive && cb != null && cb.Stage == 1 && v != cb.Fighter && !cb.Passed.Contains(v),
                ask = alive && cb != null && cb.Stage == 0 && v == cb.Fighter && cb.Helper < 0 && !cb.Asked,
                cancelAsk = alive && cb != null && cb.Stage == 0 && v == cb.Fighter && cb.Asked,
                offer = alive && cb != null && cb.Stage == 0 && cb.Asked && v != cb.Fighter && cb.Helper < 0,
                give = mine && _tp == Tp.Charity,
                salve = open && hero && Has(v, "mender") && cb!.Salve.GetValueOrDefault(v) < 2,
                lull = open && Has(v, "minstrel") && cb!.Lull.GetValueOrDefault(v) < 2,
                fire = open && hero && me.Equipped.Any(i => D(i).Gadget && !me.Spent.Contains(i) && !cb!.Fired.Contains(i)),
                recharge = alive && !(cb != null && cb.Stage == 2) && me.Spent.Any(i => me.Equipped.Contains(i) || me.Carried.Contains(i)),
                pilfer = freeP && Has(v, "pickpocket") && !me.Pilfered,
                dbl = Has(v, "burrower") && !me.DoubleSold
            };
            playable = me.Hand.Concat(me.Carried).Where(i => Play(v, i, -1, -1, true) == null).ToArray();
        }

        return Json(new
        {
            t = "st",
            ed = _ed,
            ph = (int)_ph,
            tp = (int)_tp,
            you = v,
            cur = _cur,
            solo = _solo,
            turn = _turnNo,
            rollSeq = _rollSeq, rollBy = _rollBy, dice = new[] { _die },
            players = P.Select((s, i) => new
            {
                name = s.Name, bot = s.Bot, on = s.Taken, lvl = s.Level, hand = s.Hand.Count,
                eq = s.Equipped, car = s.Carried,
                cls = s.Class, cls2 = s.Class2, race = s.Race, race2 = s.Race2, supC = s.SupC, supR = s.SupR,
                dead = s.Dead, fat = s.Fatigue, hl = s.Taken ? HandLimit(i) : 5, gear = s.Equipped.Sum(x => D(x).Bonus),
                spent = s.Spent.ToArray(), str = s.Taken ? Strength(i, null) : 0
            }),
            hand = me?.Hand,
            playable,
            can,
            need,
            cb = cbo,
            pend,
            face = _face, faceNote = _faceNote,
            deckD = _door.Count, deckT = _treas.Count, discD = _doorDisc.Count, discT = _treasDisc.Count,
            grave = _ed == "undead" ? _grave : null,
            winner = _winner,
            log = _log.TakeLast(30),
            chat = _solo ? null : _chat.Select(x => new { n = x.N, m = x.M, s = x.Seat })
        });
    }
}



