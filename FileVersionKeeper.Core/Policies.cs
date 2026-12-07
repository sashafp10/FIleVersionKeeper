namespace FileVersionKeeper.Core;

public sealed record ProcessingDecision(
    bool Passed,
    bool SizePassed,
    bool VerificationPassed,
    bool AutoDeleteEnabled,
    string Reason);

public sealed class SizeReductionPolicy
{
    public bool Passes(long originalSize, long processedSize, decimal requiredReductionPercent)
    {
        if (originalSize <= 0) return false;
        if (requiredReductionPercent < 0) throw new ArgumentOutOfRangeException(nameof(requiredReductionPercent));

        var reductionPercent = (decimal)(originalSize - processedSize) / originalSize * 100m;
        return reductionPercent >= requiredReductionPercent;
    }

    public ProcessingDecision Evaluate(
        long originalSize,
        long processedSize,
        decimal requiredReductionPercent,
        bool verificationPassed,
        bool autoDeleteEnabled)
    {
        var sizePassed = Passes(originalSize, processedSize, requiredReductionPercent);
        var passed = sizePassed && verificationPassed;
        var reason = !sizePassed
            ? "Size reduction did not reach the configured threshold."
            : !verificationPassed
                ? "Verification did not pass."
                : "Size and verification checks passed.";

        return new ProcessingDecision(passed, sizePassed, verificationPassed, autoDeleteEnabled, reason);
    }
}
