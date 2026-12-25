using System.Runtime.InteropServices;

namespace KanbanShift.Infrastructure.MacOs;

/// <summary>The few calls into Foundation and AppKit that have no other way in.</summary>
internal static partial class ObjectiveC
{
    private const string Runtime = "/usr/lib/libobjc.A.dylib";

    [LibraryImport(Runtime, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint Class(string name);

    [LibraryImport(Runtime, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint Selector(string name);

    [LibraryImport(Runtime, EntryPoint = "objc_allocateClassPair", StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint AllocateClass(nint parent, string name, nint extraBytes);

    [LibraryImport(Runtime, EntryPoint = "class_addMethod", StringMarshalling = StringMarshalling.Utf8)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static partial bool AddMethod(nint type, nint selector, nint implementation, string signature);

    [LibraryImport(Runtime, EntryPoint = "objc_registerClassPair")]
    public static partial void RegisterClass(nint type);

    [LibraryImport(Runtime, EntryPoint = "objc_autoreleasePoolPush")]
    public static partial nint PushPool();

    [LibraryImport(Runtime, EntryPoint = "objc_autoreleasePoolPop")]
    public static partial void PopPool(nint pool);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector, nint a);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector, nint a, nint b);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector, nint a, nint b, nint c);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector, double a);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Send(nint receiver, nint selector, string a);

    public static nint Call(nint receiver, string selector) => Send(receiver, Selector(selector));

    public static nint Call(nint receiver, string selector, nint a) => Send(receiver, Selector(selector), a);

    public static nint Call(nint receiver, string selector, nint a, nint b) => Send(receiver, Selector(selector), a, b);

    public static nint Call(nint receiver, string selector, nint a, nint b, nint c) => Send(receiver, Selector(selector), a, b, c);

    public static nint Call(nint receiver, string selector, double a) => Send(receiver, Selector(selector), a);

    /// <summary>An autoreleased NSString.</summary>
    public static nint Text(string value) => Send(Class("NSString"), Selector("stringWithUTF8String:"), value);

    /// <summary>BOOL is one byte. The rest of the register is undefined.</summary>
    public static bool IsTrue(nint result) => (result & 0xFF) != 0;
}
