namespace NetworkBeast.Core.Metrics;

public sealed record SummaryPart(string Key, string[] Args, bool IsConcern);

/// <summary>Plain-language overall verdict for Simple Mode, traceable to the assessments it was built from.</summary>
public sealed record HealthSummary(QualityLevel Overall, Confidence Confidence, IReadOnlyList<SummaryPart> Parts, IReadOnlyList<MetricAssessment> Evidence)
{
    public string LeadKey => $"S.Lead.{Overall}";
}

public static class HealthSummaryBuilder
{
    private static readonly QualityLevel[] Graded = [QualityLevel.Excellent, QualityLevel.Good, QualityLevel.Fair, QualityLevel.Poor, QualityLevel.Critical];

    public static HealthSummary Build(bool connected, MetricAssessment gateway, MetricAssessment target, MetricAssessment loss, MetricAssessment jitter, MetricAssessment? dns, string targetName)
    {
        var evidence = new List<MetricAssessment> { gateway, target, loss, jitter };
        if (dns is not null) evidence.Add(dns);
        var parts = new List<SummaryPart>();

        if (!connected)
        {
            parts.Add(new SummaryPart("S.NotConnected", [], true));
            return new HealthSummary(QualityLevel.Critical, Confidence.High, parts, evidence);
        }

        parts.Add(gateway.Level switch
        {
            QualityLevel.Excellent or QualityLevel.Good => new SummaryPart("S.Gw.Fast", [], false),
            QualityLevel.Fair => new SummaryPart("S.Gw.Ok", [], false),
            QualityLevel.Poor or QualityLevel.Critical => new SummaryPart("S.Gw.Slow", [], true),
            QualityLevel.Inconclusive => new SummaryPart("S.Gw.NoPing", [], false),
            _ => new SummaryPart("S.Gw.Waiting", [], false),
        });
        parts.Add(target.Level switch
        {
            QualityLevel.Excellent or QualityLevel.Good => new SummaryPart("S.Tg.Good", [targetName], false),
            QualityLevel.Fair => new SummaryPart("S.Tg.Fair", [targetName], false),
            QualityLevel.Poor or QualityLevel.Critical => new SummaryPart("S.Tg.High", [targetName], true),
            QualityLevel.Inconclusive => new SummaryPart("S.Tg.NoPing", [targetName], false),
            _ => new SummaryPart("S.Tg.Waiting", [targetName], false),
        });
        if (loss.IsGraded)
            parts.Add(loss.Level switch
            {
                QualityLevel.Excellent => new SummaryPart("S.Loss.None", [], false),
                QualityLevel.Good or QualityLevel.Fair => new SummaryPart("S.Loss.Little", [], false),
                _ => new SummaryPart("S.Loss.High", [], true),
            });
        if (jitter.IsGraded && jitter.Level >= QualityLevel.Poor) parts.Add(new SummaryPart("S.Jitter.High", [], true));
        if (dns is { Level: QualityLevel.Critical }) parts.Add(new SummaryPart("S.Dns.Fail", [], true));
        parts.Add(new SummaryPart("S.Caveat.NotGame", [], false));

        // Overall = worst trustworthy grade (enough samples, not stale). No overall grade from thin evidence:
        // a few early replies give "not enough data", never a confident "Excellent".
        var trusted = evidence.Where(e => e.IsTrustworthy).ToList();
        if (trusted.Count == 0 || !(gateway.IsTrustworthy || target.IsTrustworthy))
            return new HealthSummary(evidence.Any(e => e.Level == QualityLevel.Inconclusive) && !evidence.Any(e => e.IsGraded) ? QualityLevel.Inconclusive : QualityLevel.InsufficientData, Confidence.Low, parts, evidence);

        var worst = trusted.Select(e => e.Level).Where(Graded.Contains).Max();
        var conf = trusted.Min(e => e.Confidence);
        // The local link and the selected target must both be trustworthy for medium/high confidence overall.
        if (!gateway.IsTrustworthy || !target.IsTrustworthy) conf = Confidence.Low;
        return new HealthSummary(worst, conf, parts, evidence);
    }
}
