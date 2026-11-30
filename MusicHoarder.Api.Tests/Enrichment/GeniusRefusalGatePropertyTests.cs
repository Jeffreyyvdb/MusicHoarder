using System.Net;
using CsCheck;
using MusicHoarder.Api.Enrichment;

namespace MusicHoarder.Api.Tests.Enrichment;

public class GeniusRefusalGatePropertyTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly Gen<HttpStatusCode> Refusal = Gen.OneOf(HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests);

    [Fact]
    [Trait("Regression", "#752")]
    public void Five_refused_requests_of_one_kind_close_the_gate_for_an_hour_whatever_else_is_answered_between_them()
    {
        Gen.Select(Gen.Enum<GeniusRequest>(), Refusal.Array[5], Gen.Int[0, 3].Array[5])
            .Sample((refused, statuses, answeredOthersBefore) =>
            {
                var gate = new GeniusRefusalGate();
                var other = refused == GeniusRequest.Search ? GeniusRequest.SongPage : GeniusRequest.Search;
                for (var i = 0; i < 5; i++)
                {
                    for (var a = 0; a < answeredOthersBefore[i]; a++)
                        gate.Answered(other);
                    Assert.False(gate.IsClosed(Now), $"closed after {i} refusals");
                    gate.Refused(refused, statuses[i], retryAfter: null, Now);
                }

                Assert.True(gate.IsClosed(Now.AddMinutes(59)));
                Assert.False(gate.IsClosed(Now.AddMinutes(61)));
            });
    }

    [Fact]
    [Trait("Regression", "#752")]
    public void An_answer_of_the_refused_kind_starts_its_count_over()
    {
        Gen.Select(Gen.Enum<GeniusRequest>(), Gen.Int[1, 4], Gen.Int[0, 4])
            .Sample((kind, before, after) =>
            {
                var gate = new GeniusRefusalGate();
                for (var i = 0; i < before; i++)
                    gate.Refused(kind, HttpStatusCode.Forbidden, null, Now);
                gate.Answered(kind);
                for (var i = 0; i < after; i++)
                    gate.Refused(kind, HttpStatusCode.Forbidden, null, Now);

                Assert.False(gate.IsClosed(Now));
            });
    }
}
