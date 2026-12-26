namespace Kenny.Core.Configuration;

public enum ScanMode
{
    /// <summary>One scan job per page from the glass; the user decides after each page.</summary>
    PageByPage,

    /// <summary>One job that feeds every sheet in the ADF and reads both sides.</summary>
    Duplex,

    /// <summary>One job that feeds every sheet in the ADF and reads one side.</summary>
    Simplex,
}
