namespace CueBlind.Contracts;

public sealed class ContractValidationException : ArgumentException
{
    public ContractValidationException(string message) : base(message)
    {
    }
}
