using KeyShield.Agent.Modules.Obs;

namespace KeyShield.Obs.Tests;

internal sealed class FakeCredentials : IObsCredentialStore
{
    public string? Password { get; set; } = MockObsServer.Password;

    public string? ReadPassword() => Password;

    public void SavePassword(string password) => Password = password;

    public void DeletePassword() => Password = null;
}
