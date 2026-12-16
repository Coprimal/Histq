// The AI providers' API keys, global (no profile): Credential Manager targets `Histq/ai.<provider>`
// (CredentialTarget.ForAi), the Mac's Keychain account `ai.<provider>`. Ported from AISettings.swift at ee39bcc
// (AIKeys, 14-60) and KeychainStore.swift at ee39bcc (102-155: the in-memory twin of `-HistqKeychain memory`).
// Every call runs on a worker (a Credential Manager call blocks). Keys are never logged or put in an error: a failure
// says the target name and the Win32 code only.
// Windows:
// - The store is the app's one Credential Manager store, handed over by WindowManager at startup (Configure).
// - QA builds with `-HistqKeychain memory` keep the AI keys in a process-memory store instead (MemoryKeyStore); it
//   swaps only this store, so hosting tokens stay in Credential Manager. Shipped builds have no memory store.
// - An AI key is one Credential Manager record: a key over CredentialStore.MaxSecretBytes is refused
//   (CredentialTooLargeException), never split.
using System.ComponentModel;
using System.Diagnostics;
using Histq.Core;
using Histq.Platform.SystemServices;

namespace Histq.App.Support;

internal static class AIKeys
{
    private static ICredentialStore? s_store;

    /// <summary>Hands the app's credential store to the AI keys (WindowManager, at startup, UI thread). A QA build
    /// with <c>-HistqKeychain memory</c> keeps the keys in memory instead.</summary>
    internal static void Configure(ICredentialStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
#if HISTQ_QA
        if (QaAIFlags.MemoryKeychain)
        {
            s_store = new MemoryKeyStore();
            return;
        }
#endif
        s_store = store;
    }

    /// <summary>The keys live in the QA in-memory store (<c>-HistqKeychain memory</c>); false in shipped
    /// builds.</summary>
    internal static bool IsInMemory
    {
        get
        {
#if HISTQ_QA
            return s_store is MemoryKeyStore;
#else
            return false;
#endif
        }
    }

    private static ICredentialStore Store =>
        s_store ?? throw new InvalidOperationException("AIKeys.Configure was not called.");

    /// <summary>The target of <paramref name="provider"/>'s key, <c>Histq/ai.&lt;provider&gt;</c>.</summary>
    internal static CredentialTarget Target(AIProvider provider) => CredentialTarget.ForAi(provider.RawValue);

    /// <summary>The key, null when there is none. Throws <see cref="Win32Exception"/> when the read failed (logged
    /// with the target and code only).</summary>
    internal static Task<string?> KeyAsync(AIProvider provider) => Task.Run(() =>
    {
        CredentialTarget target = Target(provider);
        try
        {
            return Store.Read(target);
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: read of {target.Name} failed: {Describe(error)}");
            throw;
        }
    });

    /// <summary>Which providers have a key, checked without reading the keys (Save never stores an empty one); a
    /// provider whose lookup failed is left out (unknown, so not set up).</summary>
    internal static Task<IReadOnlyDictionary<AIProvider, bool>> PresenceAsync() => Task.Run(() =>
    {
        var stored = new Dictionary<AIProvider, bool>();
        foreach (AIProvider provider in AIProviders.All)
        {
            CredentialTarget target = Target(provider);
            try
            {
                stored[provider] = Store.Contains(target);
            }
            catch (Exception error)
            {
                Trace.WriteLine($"Histq: lookup of {target.Name} failed: {Describe(error)}");
            }
        }

        return (IReadOnlyDictionary<AIProvider, bool>)stored;
    });

    /// <summary>Saves <paramref name="key"/> as <paramref name="provider"/>'s. Throws <see cref="Win32Exception"/> or
    /// <see cref="CredentialTooLargeException"/> (neither holds the key).</summary>
    internal static Task SaveAsync(string key, AIProvider provider)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Task.Run(() => Store.Write(Target(provider), key));
    }

    /// <summary>Deletes <paramref name="provider"/>'s key; none is not an error. Throws <see cref="Win32Exception"/>.</summary>
    internal static Task DeleteAsync(AIProvider provider) => Task.Run(() => { Store.Delete(Target(provider)); });

    /// <summary>A failure as it may be logged or shown: the Win32 code, the size refusal or the error's type, never its
    /// text (which never holds a key, but may hold a path).</summary>
    internal static string Describe(Exception error) => error switch
    {
        Win32Exception win32 => $"Credential Manager error {win32.NativeErrorCode}",
        CredentialTooLargeException tooLarge => tooLarge.Message,
        _ => error.GetType().Name,
    };

#if HISTQ_QA
    /// <summary>
    /// The in-memory twin of <c>-HistqKeychain memory</c> (KeychainStore.swift's InMemoryKeychainBackend): the AI keys
    /// live as long as the process and never reach Credential Manager. Names compare as Credential Manager's do
    /// (ignoring case); an AI key over one blob is refused as the real store refuses it. AI keys only: no OAuth record,
    /// no profile target is ever listed.
    /// </summary>
    private sealed class MemoryKeyStore : ICredentialStore
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, string> _items = new(StringComparer.OrdinalIgnoreCase);

        public string? Read(CredentialTarget target)
        {
            lock (_gate)
                return _items.GetValueOrDefault(target.Name);
        }

        public bool Contains(CredentialTarget target)
        {
            lock (_gate)
                return _items.ContainsKey(target.Name);
        }

        public void Write(CredentialTarget target, string secret)
        {
            if (target.IsAi && System.Text.Encoding.UTF8.GetByteCount(secret) > CredentialStore.MaxSecretBytes)
                throw new CredentialTooLargeException(CredentialStore.MaxSecretBytes);
            lock (_gate)
                _items[target.Name] = secret;
        }

        public bool Delete(CredentialTarget target)
        {
            lock (_gate)
                return _items.Remove(target.Name);
        }

        public OAuthRecord? ReadOAuth(CredentialTarget target) =>
            throw new ArgumentException("The AI key store has no OAuth record.", nameof(target));

        public void WriteOAuth(CredentialTarget target, OAuthRecord record) =>
            throw new ArgumentException("The AI key store has no OAuth record.", nameof(target));

        public bool DeleteOAuth(CredentialTarget target) => false;

        public IReadOnlyList<CredentialTarget> List(string prefix = "") => [];

        public int DeleteProfile(Guid profileId) => 0;
    }
#endif
}
