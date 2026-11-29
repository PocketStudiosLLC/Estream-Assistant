using System.Text;
using EstreamAssistant.Core.Logging;
using EstreamAssistant.Core.Search;

namespace EstreamAssistant.Core.Receipts;

/// <summary>
/// Short words on till receipts and what they stand for ("SOFT CR CHSE" is SOFT CREAM CHEESE). Costco and Superstore
/// cut item names to fit the till roll and neither publishes its abbreviations, so the receipt name search also tries
/// the name with these words written out. The printed name is still searched as it is, so an eStream item that uses
/// the same short word ("CR CHEESE") is found either way.
/// The owner can add or change words in receipt-abbreviations.txt ("CHSE = CHEESE"; "PEP = PEPPERONI | PEPPER" for a
/// word that can mean more than one thing). The owner's words come before the built-in ones.
/// </summary>
public sealed class ReceiptAbbreviations
{
    /// <summary>At most this many written-out names are searched per receipt line (besides the printed name).</summary>
    public const int MaxVariants = 4;

    private readonly Dictionary<string, string[]> _words;

    public ReceiptAbbreviations(IEnumerable<KeyValuePair<string, string[]>> words)
    {
        _words = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (word, meanings) in words)
        {
            var key = Key(word);
            var list = meanings.Select(m => FuzzyMatcher.Clean(m).Trim()).Where(m => m.Length > 0 && m != key).Distinct().ToArray();
            if (key.Length > 0 && list.Length > 0 && !_words.ContainsKey(key)) _words[key] = list;
        }
    }

    public int Count => _words.Count;

    public IReadOnlyList<string>? Meanings(string word) => _words.GetValueOrDefault(Key(word));

    /// <summary>The built-in list only.</summary>
    public static ReceiptAbbreviations BuiltIn { get; } = new(Parse(BuiltInText));

    /// <summary>
    /// The owner's file first, then the built-in list. Writes a starter file (comments only) when there is none,
    /// so the owner can find it. A file that can't be read just leaves the built-in list.
    /// </summary>
    public static ReceiptAbbreviations Load(string? file, AppLog? log = null)
    {
        if (file is null) return BuiltIn;
        var own = new List<KeyValuePair<string, string[]>>();
        try
        {
            if (File.Exists(file)) own = Parse(File.ReadAllText(file)).ToList();
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, StarterFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Error("Reading the receipt abbreviations failed; using the built-in list", ex);
        }
        return new ReceiptAbbreviations(own.Concat(Parse(BuiltInText)));
    }

    /// <summary>
    /// The receipt name with its short words written out: first every word's first meaning, then (for words with more
    /// than one meaning) one name per other meaning. Empty when no word is on the list.
    /// "SOFT CR CHSE" → ["SOFT CREAM CHEESE"].
    /// </summary>
    public IReadOnlyList<string> Variants(string text)
    {
        var words = FuzzyMatcher.SplitWords(FuzzyMatcher.Clean(text));
        var meanings = words.Select(w => _words.GetValueOrDefault(w)).ToArray();
        if (meanings.All(m => m is null)) return [];

        string Join(int altWord, int altMeaning) => string.Join(' ', words.Select((w, i) =>
            meanings[i] is not { } m ? w : i == altWord ? m[altMeaning] : m[0]));

        var variants = new List<string> { Join(-1, 0) };
        for (int i = 0; i < words.Length && variants.Count < MaxVariants; i++)
            for (int j = 1; meanings[i] is { } m && j < m.Length && variants.Count < MaxVariants; j++)
                variants.Add(Join(i, j));
        return variants.Distinct().ToList();
    }

    /// <summary>"CHSE = CHEESE", "PEP = PEPPERONI | PEPPER"; # starts a comment; blank lines are skipped.</summary>
    internal static IEnumerable<KeyValuePair<string, string[]>> Parse(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw;
            var hash = line.IndexOf('#');
            if (hash >= 0) line = line[..hash];
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var word = line[..eq].Trim();
            var meanings = line[(eq + 1)..].Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (word.Length > 0 && meanings.Length > 0) yield return new(word, meanings);
        }
    }

    /// <summary>Upper case, letters and digits only (PEP'N → PEPN), like the name search's words.</summary>
    private static string Key(string word)
    {
        var sb = new StringBuilder();
        foreach (var c in FuzzyMatcher.Clean(word)) if (char.IsLetterOrDigit(c)) sb.Append(c);
        return sb.ToString();
    }

    private const string StarterFile =
        """
        # Short words on receipts and what they stand for, one per line. The app also has a built-in list;
        # words here come first. Restart the app after changing this file.
        #
        #   CHSE = CHEESE
        #   PEP = PEPPERONI | PEPPER      (a word that can mean more than one thing)
        #

        """;

    // Common Costco and Superstore till-roll short forms. Kept to words that are clearly short forms: a real word
    // ("POT", "COOK") would turn names that are fine into wrong ones.
    private const string BuiltInText =
        """
        # Brands
        KS = KIRKLAND
        KIRK = KIRKLAND
        NN = NO NAME
        PCO = PC ORGANICS
        PCBM = PC BLUE MENU

        # Dairy
        CR = CREAM
        CRM = CREAM
        CRMY = CREAMY
        CHSE = CHEESE
        CHS = CHEESE
        CHZ = CHEESE
        CHED = CHEDDAR
        CHEDDR = CHEDDAR
        CHDR = CHEDDAR
        MOZZ = MOZZARELLA
        MOZZA = MOZZARELLA
        PARM = PARMESAN
        MLK = MILK
        BTR = BUTTER
        BUTR = BUTTER
        MARG = MARGARINE
        YOG = YOGURT
        YGRT = YOGURT
        YOGRT = YOGURT
        GRK = GREEK
        LF = LACTOSE FREE | LOW FAT
        SR = SOUR
        WHPD = WHIPPED
        WHPG = WHIPPING
        HMOG = HOMOGENIZED
        SKM = SKIM

        # Meat and fish
        CHKN = CHICKEN
        CHK = CHICKEN
        CKN = CHICKEN
        BRST = BREAST
        THGH = THIGH
        THG = THIGH
        BNLS = BONELESS
        BLS = BONELESS
        SKNLS = SKINLESS
        SKLS = SKINLESS
        GRD = GROUND
        BF = BEEF
        PRK = PORK
        TURK = TURKEY
        TRKY = TURKEY
        PEP = PEPPERONI | PEPPER
        PEPP = PEPPERONI | PEPPER
        SAUS = SAUSAGE
        SSG = SAUSAGE
        BCN = BACON
        SLMN = SALMON
        SHRMP = SHRIMP
        SMKD = SMOKED
        RSTD = ROASTED
        RST = ROAST
        MARIN = MARINATED

        # Produce
        ORG = ORGANIC
        ORGN = ORGANIC
        VEG = VEGETABLE
        VEGS = VEGETABLES
        TOM = TOMATO
        TOMS = TOMATOES
        POTS = POTATOES
        PTO = POTATO
        SWT = SWEET
        STRBY = STRAWBERRY
        STRAWB = STRAWBERRY
        STRWB = STRAWBERRY
        BLBRY = BLUEBERRY
        BLUEB = BLUEBERRY
        BLUBRY = BLUEBERRY
        RASPB = RASPBERRY
        RSPBRY = RASPBERRY
        BNNA = BANANA
        BANS = BANANAS
        APPL = APPLE
        AVO = AVOCADO
        AVOC = AVOCADO
        CUKE = CUCUMBER
        CUKES = CUCUMBERS
        CUC = CUCUMBER
        LETT = LETTUCE
        LTC = LETTUCE
        ROM = ROMAINE
        BROC = BROCCOLI
        CAULI = CAULIFLOWER
        MSHRM = MUSHROOM
        MUSH = MUSHROOM
        MUSHRM = MUSHROOM
        ONN = ONION
        GRLC = GARLIC
        GRN = GREEN
        YLW = YELLOW
        GRP = GRAPE
        GRPS = GRAPES
        CHRY = CHERRY
        PINEAP = PINEAPPLE
        WTRMLN = WATERMELON
        CANT = CANTALOUPE
        MAND = MANDARIN
        CLEM = CLEMENTINE
        SPIN = SPINACH
        ARUG = ARUGULA

        # Bakery, snacks and pantry
        BRD = BREAD
        WW = WHOLE WHEAT
        CHOC = CHOCOLATE
        CHOCO = CHOCOLATE
        VAN = VANILLA
        VANL = VANILLA
        PNT = PEANUT
        PNUT = PEANUT
        PB = PEANUT BUTTER
        ALMD = ALMOND
        ALMDS = ALMONDS
        CSHW = CASHEW
        CKIE = COOKIE
        CKIES = COOKIES
        COOKIES = COOKIE
        CRKR = CRACKER
        CRKRS = CRACKERS
        TORT = TORTILLA
        TORTL = TORTILLA
        CRL = CEREAL
        GRAN = GRANOLA
        HNY = HONEY
        HN = HONEY NUT
        CINN = CINNAMON
        BRWN = BROWN
        SGR = SUGAR
        FLR = FLOUR
        BKG = BAKING
        PWDR = POWDER
        SCE = SAUCE
        DRSG = DRESSING
        DRSNG = DRESSING
        EVOO = EXTRA VIRGIN OLIVE OIL
        OLV = OLIVE
        VNGR = VINEGAR
        PSTA = PASTA
        ASST = ASSORTED
        ASSTD = ASSORTED
        VAR = VARIETY
        VRTY = VARIETY
        SPKLG = SPARKLING
        SPRKLNG = SPARKLING
        WTR = WATER
        JCE = JUICE
        JC = JUICE
        OJ = ORANGE JUICE
        BEV = BEVERAGE
        CF = COFFEE
        COF = COFFEE
        FRZ = FROZEN
        FRZN = FROZEN
        FRSH = FRESH
        NAT = NATURAL
        NATRL = NATURAL
        LS = LOW SODIUM
        SLCD = SLICED
        SLC = SLICED
        SHRD = SHREDDED
        SHRED = SHREDDED
        GRTD = GRATED
        LG = LARGE
        LRG = LARGE
        MED = MEDIUM
        SML = SMALL
        XL = EXTRA LARGE
        DZ = DOZEN
        DOZ = DOZEN

        # Household
        DET = DETERGENT
        LNDRY = LAUNDRY
        BATT = BATTERY
        BATTS = BATTERIES
        ALK = ALKALINE
        """;
}
