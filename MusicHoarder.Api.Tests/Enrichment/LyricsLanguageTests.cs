using MusicHoarder.Api.Enrichment;

namespace MusicHoarder.Api.Tests.Enrichment;

/// <summary>
/// The language hint Whisper is given. A wrong one ruins the transcription as surely as Whisper's own wrong
/// guess, so most of these check that doubtful lyrics give no hint. The lines are written for the tests.
/// </summary>
public class LyricsLanguageTests
{
    private const string English = """
        I was walking down the road with you and all of my friends
        We never knew what it was that we had to do
        And now they tell me that this is how the story ends
        But I will be there when you are looking for me too
        """;

    private const string Dutch = """
        Ik loop door de stad en ik denk aan wat jij zei
        Het is niet zo dat ik nooit meer bij jou wil zijn
        Maar als je mij nu vraagt waar ik morgen ben
        Dan weet ik het niet want ik ga nog even door
        """;

    private const string French = """
        Je marche dans la rue et je pense à toi
        Tu m'as dit que c'est pas pour moi mais je n'en sais rien
        Quand on est tous les deux il ne faut pas que tu t'en ailles
        Et si tu es là, je suis comme avec ma mère
        """;

    [Theory]
    [InlineData(English, "en")]
    [InlineData(Dutch, "nl")]
    [InlineData(French, "fr")]
    [InlineData("""
        Ich gehe durch die Stadt und ich denke nur an dich
        Es ist nicht so wie du es mir immer wieder sagst
        Wenn wir uns noch einmal sehen dann bin ich für dich da
        Aber du weißt doch auch dass ich das nicht mehr kann
        """, "de")]
    [InlineData("""
        Yo no sé lo que tú quieres de mí
        Cuando estoy contigo todo es más fácil para los dos
        Porque nunca me dices que no y ya no hay nada más
        Si te vas con él yo me voy por la noche sin ti
        """, "es")]
    [InlineData("""
        Eu não sei o que você quer de mim
        Quando estou com você tudo é mais fácil para nós
        Porque nunca me diz que não e já não tem nada mais
        Se você vai embora eu vou pela noite sem meu amor
        """, "pt")]
    [InlineData("""
        Io non so che cosa vuoi da me
        Quando sono con te tutto è più facile per noi
        Perché mi dici sempre di no ma poi non hai mai niente
        Se tu vai con lui questa notte sono solo con la mia voce
        """, "it")]
    public void clear_lyrics_give_their_language(string lyrics, string expected)
        => Assert.Equal(expected, LyricsLanguage.Detect(lyrics));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Ik hou van jou")]
    public void too_few_words_give_no_hint(string? lyrics)
        => Assert.Null(LyricsLanguage.Detect(lyrics));

    [Fact]
    public void lyrics_that_switch_language_give_no_hint()
    {
        Assert.Null(LyricsLanguage.Detect(Dutch + "\n" + English));
        Assert.Null(LyricsLanguage.Detect(French + "\n" + Dutch));
    }

    [Fact]
    public void repeated_syllables_are_not_a_language()
        => Assert.Null(LyricsLanguage.Detect(string.Join('\n', Enumerable.Repeat("La la la la, na na na na, ooh", 20))));

    [Fact]
    public void an_english_hook_in_a_korean_song_gives_no_hint()
        => Assert.Null(LyricsLanguage.Detect(English + "\n" + string.Join('\n', Enumerable.Repeat("널 바라보고 있어도 아무 말도 하지 못해", 6))));

    [Fact]
    public void a_language_outside_the_table_gives_no_hint()
        => Assert.Null(LyricsLanguage.Detect("""
            Jag går genom staden och jag tänker på dig
            Det är inte så att jag aldrig vill vara med dig igen
            Men om du frågar mig var jag är i morgon
            Då vet jag inte för jag ska gå vidare en stund till
            """));
}
