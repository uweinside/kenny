namespace Kenny.Core.Escl;

/// <summary>Why a scanner could not be checked. The UI turns these into messages.</summary>
public enum ProbeFailure
{
    Unreachable,
    Timeout,
    InvalidResponse,
}
