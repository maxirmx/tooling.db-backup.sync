// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.

using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DbBackup.RemoteSync;

internal static class DestinationDirectoryHandle
{
    private const uint ReadAttributes = 0x0080;
    private const uint Traverse = 0x0020;
    private const uint ReadControl = 0x00020000;
    private const uint WriteDac = 0x00040000;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint Synchronize = 0x00100000;
    private const uint FileDirectory = 0x00000001;
    private const uint FileSynchronousIo = 0x00000020;
    private const uint FileOpenReparsePoint = 0x00200000;
    private const uint FileOpen = 1;
    private const uint FileOpenIf = 3;
    private const uint CaseInsensitive = 0x0040;
    private const int FileNotFound = 2;
    private const int PathNotFound = 3;
    private static readonly char[] InvalidNameCharacters = Path.GetInvalidFileNameChars();

    public static SafeFileHandle? Open(string path, bool create)
    {
        var fullPath = SettingsStore.NormalizeDestinationPath(path);
        var root = Path.GetPathRoot(fullPath);
        if (fullPath is null || root is null || fullPath.StartsWith(@"\\", StringComparison.Ordinal) || fullPath == root)
        {
            throw new IOException($"The destination must be a local directory below a drive root: {path}");
        }

        var components = fullPath[root.Length..].Split(Path.DirectorySeparatorChar);
        if (components.Any(component => component.Length == 0 || component.EndsWith('.') || component.EndsWith(' ') ||
                component.IndexOfAny(InvalidNameCharacters) >= 0))
        {
            throw new IOException($"The destination contains an invalid directory name: {fullPath}");
        }

        SafeFileHandle? parent = CreateFile(
            @"\\?\" + root,
            Traverse | ReadAttributes,
            FileShare.Read | FileShare.Write,
            IntPtr.Zero,
            FileMode.Open,
            BackupSemantics | OpenReparsePoint,
            IntPtr.Zero);

        try
        {
            if (parent.IsInvalid)
            {
                return HandleOpenError(fullPath, Marshal.GetLastPInvokeError(), create);
            }

            VerifyDirectory(parent, fullPath);
            for (var index = 0; index < components.Length; index++)
            {
                var access = index == components.Length - 1 ? ReadControl | WriteDac : Traverse;
                var child = OpenChild(parent, components[index], access, create, fullPath);
                parent.Dispose();
                parent = child;
                if (parent is null)
                {
                    return null;
                }

                VerifyDirectory(parent, fullPath);
            }

            var destination = parent;
            parent = null;
            return destination;
        }
        finally
        {
            parent?.Dispose();
        }
    }

    private static SafeFileHandle? OpenChild(
        SafeFileHandle parent, string name, uint access, bool create, string fullPath)
    {
        var nameBuffer = Marshal.StringToHGlobalUni(name);
        try
        {
            var namePointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            try
            {
                var nameLength = checked((ushort)(name.Length * sizeof(char)));
                Marshal.StructureToPtr(new UnicodeString { Length = nameLength, MaximumLength = nameLength, Buffer = nameBuffer },
                    namePointer, fDeleteOld: false);
                var attributes = new ObjectAttributes
                {
                    Length = Marshal.SizeOf<ObjectAttributes>(),
                    RootDirectory = parent.DangerousGetHandle(),
                    ObjectName = namePointer,
                    Attributes = CaseInsensitive,
                };
                // Each name is a single component relative to an already verified parent handle.
                var status = NtCreateFile(
                    out var child,
                    access | ReadAttributes | Synchronize,
                    ref attributes,
                    out _,
                    IntPtr.Zero,
                    fileAttributes: 0,
                    FileShare.Read | FileShare.Write,
                    create ? FileOpenIf : FileOpen,
                    FileDirectory | FileSynchronousIo | FileOpenReparsePoint,
                    IntPtr.Zero,
                    eaLength: 0);
                GC.KeepAlive(parent);
                if (status >= 0 && !child.IsInvalid)
                {
                    return child;
                }

                child.Dispose();
                return HandleOpenError(fullPath, (int)RtlNtStatusToDosError(status), create);
            }
            finally
            {
                Marshal.FreeHGlobal(namePointer);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(nameBuffer);
        }
    }

    private static SafeFileHandle? HandleOpenError(string path, int error, bool create)
    {
        if (!create && error is FileNotFound or PathNotFound)
        {
            return null;
        }

        throw new IOException($"Could not open destination directory: {path}", new Win32Exception(error));
    }

    private static void VerifyDirectory(SafeFileHandle handle, string path)
    {
        var attributes = File.GetAttributes(handle);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
        {
            throw new IOException($"The destination and its parent directories must not be reparse points: {path}");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public UIntPtr Information;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        FileShare shareMode,
        IntPtr securityAttributes,
        FileMode creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(
        out SafeFileHandle handle,
        uint desiredAccess,
        ref ObjectAttributes objectAttributes,
        out IoStatusBlock ioStatusBlock,
        IntPtr allocationSize,
        uint fileAttributes,
        FileShare shareMode,
        uint createDisposition,
        uint createOptions,
        IntPtr eaBuffer,
        uint eaLength);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint RtlNtStatusToDosError(int status);
}
