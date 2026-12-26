namespace Kenny.Core.Transfer;

/// <summary>What a running export, check or restore is doing.</summary>
public enum TransferPhase
{
    Preparing,
    WritingRecords,
    WritingFiles,
    CheckingFiles,
    CheckingRecords,
    RestoringFiles,
    RestoringRecords,
    Finishing,
}
