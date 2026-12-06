using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

// Read the names of kernel sections held by a single candidate PostgreSQL process.
// The caller pins the process handle throughout identification and recovery.
public static class GcPostgresMapping
{
    [StructLayout(LayoutKind.Sequential)]
    private struct HandleEntry
    {
        public IntPtr Handle;
        public uint Flags, ObjectType;
        public System.Runtime.InteropServices.ComTypes.FILETIME CaptureTime;
        public uint Attributes, GrantedAccess, HandleCount, PointerCount, PagedPoolCharge, NonPagedPoolCharge;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public ushort TypeNameLength;
        public IntPtr TypeName;
        public ushort ObjectNameLength;
        public IntPtr ObjectName;
        // Space for the trailing, pointer-aligned type-specific union in PSS_HANDLE_ENTRY.
        public ThreadInformation TypeSpecificInformation;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadInformation
    {
        public uint ExitStatus;
        public IntPtr TebBaseAddress;
        public uint ProcessId, ThreadId;
        public UIntPtr AffinityMask;
        public int Priority, BasePriority;
        public IntPtr Win32StartAddress;
    }
    [DllImport("kernel32.dll")] private static extern int PssCaptureSnapshot(IntPtr process, int flags, int context, out IntPtr snapshot);
    [DllImport("kernel32.dll")] private static extern int PssFreeSnapshot(IntPtr process, IntPtr snapshot);
    [DllImport("kernel32.dll")] private static extern int PssWalkMarkerCreate(IntPtr allocator, out IntPtr marker);
    [DllImport("kernel32.dll")] private static extern int PssWalkMarkerFree(IntPtr marker);
    [DllImport("kernel32.dll")] private static extern int PssWalkSnapshot(IntPtr snapshot, int informationClass, IntPtr marker, out HandleEntry entry, int size);

    public static bool HoldsClusterSection(IntPtr process, string section, int sessionId)
    {
        string objectPath = @"\BaseNamedObjects\" + section;
        string sessionPath = @"\Sessions\" + sessionId + objectPath;
        IntPtr snapshot, marker;
        int error = PssCaptureSnapshot(process, 4 | 8 | 32, 0, out snapshot); // handles, names and object types
        if (error != 0) throw new Win32Exception(error);
        try
        {
            error = PssWalkMarkerCreate(IntPtr.Zero, out marker);
            if (error != 0) throw new Win32Exception(error);
            try
            {
                HandleEntry entry;
                while ((error = PssWalkSnapshot(snapshot, 2, marker, out entry, Marshal.SizeOf(typeof(HandleEntry)))) == 0)
                {
                    if (entry.ObjectType != 5 || (entry.Flags & 2) == 0 || entry.ObjectName == IntPtr.Zero) continue;
                    string name = Marshal.PtrToStringUni(entry.ObjectName, entry.ObjectNameLength / 2).TrimEnd((char)0);
                    if (name == sessionPath || (sessionId == 0 && name == objectPath)) return true;
                }
                if (error != 259) throw new Win32Exception(error); // ERROR_NO_MORE_ITEMS
                return false;
            }
            finally { PssWalkMarkerFree(marker); }
        }
        finally { PssFreeSnapshot(new IntPtr(-1), snapshot); }
    }
}
