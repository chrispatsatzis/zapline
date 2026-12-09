using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Zapline.Core.Profiles;

/// <summary>
/// The few Security.framework calls <see cref="KeychainSecretProtector"/> needs: read, add and delete one generic password in
/// the user's default (login) keychain. Failures other than "not found" throw CryptographicException.
/// </summary>
[SupportedOSPlatform("macos")]
internal static unsafe partial class MacKeychain
{
    private const string SecurityLib = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int ErrSecDuplicateItem = -25299;
    private const int ErrSecItemNotFound = -25300;
    private const uint CFStringEncodingUtf8 = 0x08000100;

    public static byte[]? GetOrCreateKey(string service, string account, int size, bool create)
    {
        var existing = Read(service, account);
        if (existing is not null || !create)
        {
            return existing;
        }

        var key = RandomNumberGenerator.GetBytes(size);
        var status = Add(service, account, key);
        if (status == ErrSecDuplicateItem)
        {
            // Another process stored one between our read and add: use theirs, so both encrypt with the same key.
            return Read(service, account) ?? throw new CryptographicException("The keychain reported a settings key it then could not find.");
        }

        Check(status, "Storing the settings key in the keychain");
        return key;
    }

    public static byte[]? Read(string service, string account)
    {
        using var cf = new CfScope();
        var query = cf.Dictionary(
            (Symbols.Class, Symbols.ClassGenericPassword),
            (Symbols.AttrService, cf.String(service)),
            (Symbols.AttrAccount, cf.String(account)),
            (Symbols.ReturnData, Symbols.True),
            (Symbols.MatchLimit, Symbols.MatchLimitOne));
        var status = SecItemCopyMatching(query, out var result);
        if (status == ErrSecItemNotFound)
        {
            return null;
        }

        Check(status, "Reading the settings key from the keychain");
        if (result == IntPtr.Zero)
        {
            throw new CryptographicException("The keychain returned no data for the settings key.");
        }

        cf.Own(result);
        if (CFGetTypeID(result) != CFDataGetTypeID())
        {
            throw new CryptographicException("The keychain returned something other than data for the settings key.");
        }

        return new ReadOnlySpan<byte>(CFDataGetBytePtr(result), checked((int)CFDataGetLength(result))).ToArray();
    }

    /// <summary>Removes the item. True when there was one. Used by tests and by nothing else.</summary>
    public static bool Delete(string service, string account)
    {
        using var cf = new CfScope();
        var query = cf.Dictionary(
            (Symbols.Class, Symbols.ClassGenericPassword),
            (Symbols.AttrService, cf.String(service)),
            (Symbols.AttrAccount, cf.String(account)));
        var status = SecItemDelete(query);
        if (status == ErrSecItemNotFound)
        {
            return false;
        }

        Check(status, "Deleting the settings key from the keychain");
        return true;
    }

    private static int Add(string service, string account, byte[] data)
    {
        using var cf = new CfScope();
        var attributes = cf.Dictionary(
            (Symbols.Class, Symbols.ClassGenericPassword),
            (Symbols.AttrService, cf.String(service)),
            (Symbols.AttrAccount, cf.String(account)),
            (Symbols.AttrLabel, cf.String(service + " settings key")),
            (Symbols.ValueData, cf.Data(data)));
        return SecItemAdd(attributes, IntPtr.Zero);
    }

    private static void Check(int status, string what)
    {
        if (status != 0)
        {
            var reason = status switch
            {
                -128 => "the request was cancelled",
                -25293 => "authorization failed",
                -25308 => "user interaction is not allowed (is the keychain locked?)",
                _ => null,
            };
            throw new CryptographicException($"{what} failed: OSStatus {status}{(reason is null ? "" : $", {reason}")}.");
        }
    }

    /// <summary>The framework constants (CFStringRef and CFBooleanRef globals, and the dictionary callback structs).</summary>
    private static class Symbols
    {
        private static readonly IntPtr Security = NativeLibrary.Load(SecurityLib);
        private static readonly IntPtr CoreFoundation = NativeLibrary.Load(CoreFoundationLib);

        public static readonly IntPtr Class = Value(Security, "kSecClass");
        public static readonly IntPtr ClassGenericPassword = Value(Security, "kSecClassGenericPassword");
        public static readonly IntPtr AttrService = Value(Security, "kSecAttrService");
        public static readonly IntPtr AttrAccount = Value(Security, "kSecAttrAccount");
        public static readonly IntPtr AttrLabel = Value(Security, "kSecAttrLabel");
        public static readonly IntPtr ValueData = Value(Security, "kSecValueData");
        public static readonly IntPtr ReturnData = Value(Security, "kSecReturnData");
        public static readonly IntPtr MatchLimit = Value(Security, "kSecMatchLimit");
        public static readonly IntPtr MatchLimitOne = Value(Security, "kSecMatchLimitOne");
        public static readonly IntPtr True = Value(CoreFoundation, "kCFBooleanTrue");

        // Structs, not pointers: CFDictionaryCreate takes their addresses.
        public static readonly IntPtr KeyCallBacks = NativeLibrary.GetExport(CoreFoundation, "kCFTypeDictionaryKeyCallBacks");
        public static readonly IntPtr ValueCallBacks = NativeLibrary.GetExport(CoreFoundation, "kCFTypeDictionaryValueCallBacks");

        private static IntPtr Value(IntPtr library, string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(library, name));
    }

    /// <summary>Releases every CF object it created or was handed (the dictionaries retain what they hold).</summary>
    private sealed class CfScope : IDisposable
    {
        private readonly List<IntPtr> _owned = [];

        public IntPtr String(string value) => Own(CFStringCreateWithCString(IntPtr.Zero, value, CFStringEncodingUtf8));

        public IntPtr Data(byte[] value)
        {
            fixed (byte* bytes = value)
            {
                return Own(CFDataCreate(IntPtr.Zero, bytes, value.Length));
            }
        }

        public IntPtr Dictionary(params ReadOnlySpan<(IntPtr Key, IntPtr Value)> pairs)
        {
            var keys = stackalloc IntPtr[pairs.Length];
            var values = stackalloc IntPtr[pairs.Length];
            for (var i = 0; i < pairs.Length; i++)
            {
                keys[i] = pairs[i].Key;
                values[i] = pairs[i].Value;
            }

            return Own(CFDictionaryCreate(IntPtr.Zero, keys, values, pairs.Length, Symbols.KeyCallBacks, Symbols.ValueCallBacks));
        }

        public IntPtr Own(IntPtr cf)
        {
            if (cf == IntPtr.Zero)
            {
                throw new CryptographicException("CoreFoundation could not create an object for a keychain query.");
            }

            _owned.Add(cf);
            return cf;
        }

        public void Dispose()
        {
            foreach (var cf in _owned)
            {
                CFRelease(cf);
            }

            _owned.Clear();
        }
    }

    [LibraryImport(SecurityLib)]
    private static partial int SecItemCopyMatching(IntPtr query, out IntPtr result);

    [LibraryImport(SecurityLib)]
    private static partial int SecItemAdd(IntPtr attributes, IntPtr result);

    [LibraryImport(SecurityLib)]
    private static partial int SecItemDelete(IntPtr query);

    [LibraryImport(CoreFoundationLib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr CFStringCreateWithCString(IntPtr allocator, string value, uint encoding);

    [LibraryImport(CoreFoundationLib)]
    private static partial IntPtr CFDataCreate(IntPtr allocator, byte* bytes, nint length);

    [LibraryImport(CoreFoundationLib)]
    private static partial nint CFDataGetLength(IntPtr data);

    [LibraryImport(CoreFoundationLib)]
    private static partial byte* CFDataGetBytePtr(IntPtr data);

    [LibraryImport(CoreFoundationLib)]
    private static partial IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr* keys, IntPtr* values, nint count, IntPtr keyCallBacks, IntPtr valueCallBacks);

    [LibraryImport(CoreFoundationLib)]
    private static partial nuint CFGetTypeID(IntPtr cf);

    [LibraryImport(CoreFoundationLib)]
    private static partial nuint CFDataGetTypeID();

    [LibraryImport(CoreFoundationLib)]
    private static partial void CFRelease(IntPtr cf);
}
