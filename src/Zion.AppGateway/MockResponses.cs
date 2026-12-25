namespace Zion.AppGateway;

/// <summary>The mock responses in use.</summary>
public sealed class MockResponses
{
    private volatile IReadOnlyDictionary<string, MockResponse> _mocks =
        new Dictionary<string, MockResponse>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Replaces all mock responses.</summary>
    public void Use(IReadOnlyList<MockResponse> mocks)
    {
        var byName = new Dictionary<string, MockResponse>(StringComparer.OrdinalIgnoreCase);
        foreach (var mock in mocks)
        {
            byName[mock.Name] = mock;
        }

        // One swap, so another thread never sees half of a change.
        _mocks = byName;
    }

    public MockResponse? Find(string name) => _mocks.GetValueOrDefault(name);
}
