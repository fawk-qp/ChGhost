namespace ChGhost.Core.Models;

public sealed class BoardRecognitionResult
{
    public BoardRecognitionResult(
        char[,] rawGrid,
        double[,,] classScores,
        double[,] confidences,
        string rawFen,
        double meanConfidence = 1.0,
        double minConfidence = 1.0)
    {
        RawGrid = rawGrid;
        ClassScores = classScores;
        Confidences = confidences;
        RawFen = rawFen;
        MeanConfidence = meanConfidence;
        MinConfidence = minConfidence;
    }

    public char[,] RawGrid { get; }
    public double[,,] ClassScores { get; }
    public double[,] Confidences { get; }
    public string RawFen { get; }
    public double MeanConfidence { get; }
    public double MinConfidence { get; }
}
