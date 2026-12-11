using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// The language a song's lyrics are written in, when they are clearly in one. Whisper decides the language from
/// the first half minute of audio and transcribes the whole song in it, so a wrong guess turns a French song
/// into English words that match nothing.
///
/// A wrong hint does the same damage, so anything doubtful gives null and leaves the guess to Whisper: too few
/// words, a language that is not in the table, or lyrics that switch languages.
/// </summary>
public static partial class LyricsLanguage
{
    private const int MinWords = 30;

    private const char LastLatinLetter = '\u024F';

    /// <summary>The share of the words that must be the language's own function words.</summary>
    private const double MinShare = 0.25;

    /// <summary>The most words that only another language explains, per word the chosen one explains.</summary>
    private const double MaxForeign = 0.15;

    /// <summary>How many different function words there must be, so a few that another language shares cannot pass.</summary>
    private const int MinDistinct = 10;

    /// <summary>The most letters that may be outside the Latin alphabet: a Korean song with an English hook is neither.</summary>
    private const double MaxNonLatin = 0.1;

    /// <summary>Each language's commonest function words, keyed by the ISO 639-1 code Whisper takes.</summary>
    private static readonly FrozenDictionary<string, FrozenSet<string>> FunctionWords = new Dictionary<string, string>
    {
        ["en"] = "the and you that this with for my your me im its it is was are be been of to in on at we they she he her his our have has had do don does did didn no not what when where who how all just like get got know can won wouldn couldn will if so but from up out down now them there then an as or by would could should never ain cause about ll ve re yeah baby gonna wanna gotta cuz em",
        ["nl"] = "de het een en ik je jij jou jouw mijn mn me mij niet geen dat die dit deze is ben bent was zijn hij zij ze we wij van voor met op aan in naar bij uit over om te als dan maar want of ook nog wel al heb hebt heeft had hebben ga gaat gaan kan kunnen wil wilt moet moeten weet wat wie waar hoe toen nu nooit altijd alles er hier daar door zo doe zeg jullie",
        ["de"] = "der die das den dem des ein eine einen einem einer und ich du er sie es wir ihr mich dich mir dir mein meine meinen dein deine nicht kein keine ist bin bist sind war hab habe hast hat haben von für mit auf an in im am zu zum zur aus bei nach über um wie was wer wo wenn dann aber oder auch noch nur schon so doch mehr alles immer nie kann will muss weil dass uns euch sich",
        ["fr"] = "le la les un une des du de et je tu il elle on nous vous ils elles me te se mon ma mes ton ta tes son sa ses ne pas plus que qu qui quoi ce cette ces est suis es sont était ai as ont dans sur pour par avec sans mais ou où si comme quand tout tous toute rien jamais toujours en au aux moi toi lui fait faut",
        ["es"] = "el la los las un una unos yo tú tu él ella nosotros me te se le les lo mi mis tus su sus no ni que qué quien es soy eres está estoy estás son era fue he has ha han de del en con por para sin al como cómo cuando cuándo donde si sí pero más muy ya todo toda todos nada nunca siempre porque conmigo contigo quiero voy va vamos hay eso esta este esto",
        ["pt"] = "os as um uma eu tu você vocês ele ela nós me te se lhe meu minha meus minhas teu tua seu sua não nem que quem sou és está estou são era foi do da dos das de no na nos nas em com por pra para sem ao como quando onde mas ou mais muito já tudo todo toda nada nunca sempre porque vou vai vamos tem tenho isso esse essa este esta",
        ["it"] = "il lo la gli le un uno una io tu lui lei noi voi mi ti si ci vi ne mio mia miei tuo tua suo sua non né che chi sono sei siamo era ho hai ha hanno di del della dei delle dell da dal dalla in nel nella con su sul per tra fra al alla come quando dove se ma più molto già tutto tutta tutti niente mai sempre perché anche questo questa quello me te poi cosa",
        ["af"] = "die het en ek jy jou my nie geen dat dit hierdie is was sy hy ons van vir met op aan in na by uit oor om te as dan maar want of ook nog wel al sal kan moet wil wat wie waar hoe toe nou nooit altyd alles daar hier deur so sê daai hulle julle haar hom gaan gee weet een wees word vat teen weer jul",
        ["ca"] = "el la els les un una uns jo tu ell ella nosaltres em et es ens us li mi meu meva teu teva seu seva no ni que qui és sóc ets som són era he has ha han de del dels en amb per sense al als com quan on si però més molt ja tot tota tots res mai sempre perquè aquest aquesta això vull vaig va anem hi ho fins dins cada avui",
    }.ToFrozenDictionary(l => l.Key, l => l.Value.Split(' ').ToFrozenSet());

    /// <summary>The ISO 639-1 code of the language <paramref name="lyrics"/> is clearly in, else null.</summary>
    public static string? Detect(string? lyrics)
    {
        var words = Words(lyrics);
        if (words.Count < MinWords || NonLatinShare(words) > MaxNonLatin)
            return null;

        var known = words.Select(w => FunctionWords.Where(l => l.Value.Contains(w)).Select(l => l.Key).ToList()).ToList();
        var (language, own) = FunctionWords.Keys
            .Select(l => (Language: l, Own: known.Count(k => k.Contains(l))))
            .MaxBy(l => l.Own);
        var foreign = known.Count(k => k.Count > 0 && !k.Contains(language));
        var distinct = words.Distinct().Count(FunctionWords[language].Contains);

        return own >= MinShare * words.Count && foreign <= MaxForeign * own && distinct >= MinDistinct ? language : null;
    }

    private static double NonLatinShare(List<string> words)
        => (double)words.Sum(w => w.Count(c => c > LastLatinLetter)) / words.Sum(w => w.Length);

    /// <summary>
    /// Lower-case words of two letters or more. An apostrophe ends a word, so "j'ai" gives "ai" and "I'll" gives
    /// "ll"; the single letters around it are shared by too many languages to tell them apart. A word sung several
    /// times in a row counts once, or "la la la" would read as Italian.
    /// </summary>
    private static List<string> Words(string? lyrics)
    {
        var words = new List<string>();
        foreach (Match match in WordPattern().Matches((lyrics ?? string.Empty).Normalize(NormalizationForm.FormC)))
        {
            var word = match.Value.ToLowerInvariant();
            if (words.Count == 0 || words[^1] != word)
                words.Add(word);
        }

        return words;
    }

    [GeneratedRegex(@"\p{L}{2,}")]
    private static partial Regex WordPattern();
}
