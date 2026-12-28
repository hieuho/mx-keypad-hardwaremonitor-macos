namespace Loupedeck.HardwareMonitorPlugin
{
    using System;
    using System.Collections.Generic;
    using System.Runtime.InteropServices;

    // Native readings for macOS. Everything here is readable without root:
    //   CPU load     host_statistics(HOST_CPU_LOAD_INFO) tick counters, sampled as deltas
    //   RAM          host_statistics64(HOST_VM_INFO64) page counters + hw.memsize
    //   GPU load     IORegistry AGXAccelerator > PerformanceStatistics > Device Utilization %
    //   Disk I/O     IORegistry IOBlockStorageDriver > Statistics > Bytes (Read) / Bytes (Write)
    //   Battery      IORegistry AppleSmartBattery
    //   Network      getifaddrs AF_LINK entries, if_data byte counters
    // CPU/GPU temperature and the CPU clock are not exposed to user space on Apple Silicon, so they are not read.
    internal static class MacosHardware
    {
        private const String LibSystem = "/usr/lib/libSystem.B.dylib";
        private const String IOKitFramework = "/System/Library/Frameworks/IOKit.framework/IOKit";
        private const String CoreFoundationFramework = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

        private const Int32 KernSuccess = 0;
        private const Int32 HostCpuLoadInfoFlavor = 3;
        private const Int32 HostVmInfo64Flavor = 4;

        // sizeof(host_cpu_load_info_data_t) / sizeof(integer_t), and sizeof(vm_statistics64_data_t) / sizeof(integer_t).
        private const UInt32 CpuLoadInfoCount = 4;
        private const UInt32 VmInfo64Count = 38;

        private const UInt32 CFStringEncodingUTF8 = 0x08000100;
        private const Int32 CFNumberSInt64Type = 4;

        // getifaddrs entry layout (struct ifaddrs, 64-bit Darwin) and struct if_data offsets.
        private const Int32 IfaNext = 0;
        private const Int32 IfaName = 8;
        private const Int32 IfaFlags = 16;
        private const Int32 IfaAddr = 24;
        private const Int32 IfaData = 48;
        private const Int32 IfiIbytes = 40;
        private const Int32 IfiObytes = 44;
        private const Int32 SockaddrFamily = 1;
        private const Int32 AfLink = 18;
        private const UInt32 IffUp = 0x1;
        private const UInt32 IffLoopback = 0x8;

        private static readonly UInt32 HostPort = mach_host_self();
        private static readonly Object KeyLock = new();
        private static readonly Dictionary<String, IntPtr> Keys = new();

        [StructLayout(LayoutKind.Sequential)]
        private struct HostCpuLoadInfo
        {
            public UInt32 User;
            public UInt32 System;
            public UInt32 Idle;
            public UInt32 Nice;
        }

        // Field order and sizes follow vm_statistics64 in <mach/vm_statistics.h> (152 bytes).
        [StructLayout(LayoutKind.Sequential)]
        private struct VmStatistics64
        {
            public UInt32 FreeCount;
            public UInt32 ActiveCount;
            public UInt32 InactiveCount;
            public UInt32 WireCount;
            public UInt64 ZeroFillCount;
            public UInt64 Reactivations;
            public UInt64 Pageins;
            public UInt64 Pageouts;
            public UInt64 Faults;
            public UInt64 CowFaults;
            public UInt64 Lookups;
            public UInt64 Hits;
            public UInt64 Purges;
            public UInt32 PurgeableCount;
            public UInt32 SpeculativeCount;
            public UInt64 Decompressions;
            public UInt64 Compressions;
            public UInt64 Swapins;
            public UInt64 Swapouts;
            public UInt32 CompressorPageCount;
            public UInt32 ThrottledCount;
            public UInt32 ExternalPageCount;
            public UInt32 InternalPageCount;
            public UInt64 TotalUncompressedPagesInCompressor;
        }

        [DllImport(LibSystem)]
        private static extern UInt32 mach_host_self();

        [DllImport(LibSystem)]
        private static extern Int32 host_statistics(UInt32 host, Int32 flavor, ref HostCpuLoadInfo info, ref UInt32 count);

        [DllImport(LibSystem)]
        private static extern Int32 host_statistics64(UInt32 host, Int32 flavor, ref VmStatistics64 info, ref UInt32 count);

        [DllImport(LibSystem)]
        private static extern Int32 sysctlbyname(String name, ref Int64 value, ref UIntPtr length, IntPtr newValue, UIntPtr newLength);

        [DllImport(LibSystem)]
        private static extern Int32 getifaddrs(out IntPtr interfaces);

        [DllImport(LibSystem)]
        private static extern void freeifaddrs(IntPtr interfaces);

        [DllImport(IOKitFramework)]
        private static extern IntPtr IOServiceMatching(String name);

        [DllImport(IOKitFramework)]
        private static extern Int32 IOServiceGetMatchingServices(UInt32 mainPort, IntPtr matching, out UInt32 iterator);

        [DllImport(IOKitFramework)]
        private static extern UInt32 IOIteratorNext(UInt32 iterator);

        [DllImport(IOKitFramework)]
        private static extern Int32 IOObjectRelease(UInt32 entry);

        [DllImport(IOKitFramework)]
        private static extern Int32 IORegistryEntryCreateCFProperties(UInt32 entry, out IntPtr properties, IntPtr allocator, UInt32 options);

        [DllImport(CoreFoundationFramework)]
        private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, String cString, UInt32 encoding);

        [DllImport(CoreFoundationFramework)]
        private static extern IntPtr CFDictionaryGetValue(IntPtr dictionary, IntPtr key);

        [DllImport(CoreFoundationFramework)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern Boolean CFNumberGetValue(IntPtr number, Int32 type, out Int64 value);

        [DllImport(CoreFoundationFramework)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern Boolean CFBooleanGetValue(IntPtr boolean);

        [DllImport(CoreFoundationFramework)]
        private static extern UInt64 CFGetTypeID(IntPtr cf);

        [DllImport(CoreFoundationFramework)]
        private static extern UInt64 CFDictionaryGetTypeID();

        [DllImport(CoreFoundationFramework)]
        private static extern UInt64 CFNumberGetTypeID();

        [DllImport(CoreFoundationFramework)]
        private static extern UInt64 CFBooleanGetTypeID();

        [DllImport(CoreFoundationFramework)]
        private static extern void CFRelease(IntPtr cf);

        // Cumulative tick counters. They are natural_t (32-bit) and wrap; callers take deltas with unchecked UInt32 arithmetic.
        public static Boolean TryReadCpuTicks(out UInt32 busyTicks, out UInt32 totalTicks)
        {
            var info = new HostCpuLoadInfo();
            var count = CpuLoadInfoCount;
            if (host_statistics(HostPort, HostCpuLoadInfoFlavor, ref info, ref count) != KernSuccess)
            {
                busyTicks = 0;
                totalTicks = 0;
                return false;
            }

            busyTicks = info.User + info.System + info.Nice;
            totalTicks = busyTicks + info.Idle;
            return true;
        }

        // "Used" follows Activity Monitor's Memory Used: app memory (internal pages minus purgeable) + wired + compressed.
        public static Boolean TryReadMemory(out UInt64 usedBytes, out UInt64 totalBytes)
        {
            totalBytes = ReadSysctlUInt64("hw.memsize");
            var pageSize = ReadSysctlUInt64("hw.pagesize");
            var vm = new VmStatistics64();
            var count = VmInfo64Count;
            if (totalBytes == 0 || pageSize == 0 || host_statistics64(HostPort, HostVmInfo64Flavor, ref vm, ref count) != KernSuccess)
            {
                usedBytes = 0;
                return false;
            }

            var appPages = vm.InternalPageCount > vm.PurgeableCount ? (UInt64)(vm.InternalPageCount - vm.PurgeableCount) : 0UL;
            var usedPages = appPages + vm.WireCount + vm.CompressorPageCount;
            usedBytes = Math.Min(totalBytes, usedPages * pageSize);
            return true;
        }

        // Highest "Device Utilization %" across the GPU accelerators, or null if none reports it.
        public static Double? GpuLoadPercent()
        {
            Double? best = null;
            ForEachService("AGXAccelerator", service =>
            {
                var properties = CopyProperties(service);
                if (properties == IntPtr.Zero)
                {
                    return;
                }

                try
                {
                    if (TryNumber(ValueOf(properties, "PerformanceStatistics"), "Device Utilization %", out var percent))
                    {
                        var load = Math.Min(100.0, Math.Max(0.0, percent));
                        if (!best.HasValue || load > best.Value)
                        {
                            best = load;
                        }
                    }
                }
                finally
                {
                    CFRelease(properties);
                }
            });

            return best;
        }

        // Cumulative bytes over all block storage drivers. Only the drivers that publish statistics contribute.
        public static Boolean TryReadDiskBytes(out UInt64 readBytes, out UInt64 writtenBytes)
        {
            UInt64 read = 0;
            UInt64 written = 0;
            var found = false;
            ForEachService("IOBlockStorageDriver", service =>
            {
                var properties = CopyProperties(service);
                if (properties == IntPtr.Zero)
                {
                    return;
                }

                try
                {
                    var statistics = ValueOf(properties, "Statistics");
                    if (TryNumber(statistics, "Bytes (Read)", out var r) && TryNumber(statistics, "Bytes (Write)", out var w))
                    {
                        read += (UInt64)r;
                        written += (UInt64)w;
                        found = true;
                    }
                }
                finally
                {
                    CFRelease(properties);
                }
            });

            readBytes = read;
            writtenBytes = written;
            return found;
        }

        // Battery from the first AppleSmartBattery service. Returns false on Macs without a battery.
        // timeRemainingMinutes is -1 while macOS has no estimate.
        public static Boolean TryReadBattery(out Double percent, out Boolean charging, out Boolean onAc, out Int64 timeRemainingMinutes)
        {
            Double p = 0;
            Boolean isCharging = false;
            Boolean externalConnected = false;
            Int64 minutes = -1;
            var found = false;
            ForEachService("AppleSmartBattery", service =>
            {
                if (found)
                {
                    return;
                }

                var properties = CopyProperties(service);
                if (properties == IntPtr.Zero)
                {
                    return;
                }

                try
                {
                    if (TryNumber(properties, "CurrentCapacity", out var current)
                        && TryNumber(properties, "MaxCapacity", out var max)
                        && max > 0)
                    {
                        p = 100.0 * current / max;
                        TryBoolean(properties, "IsCharging", out isCharging);
                        TryBoolean(properties, "ExternalConnected", out externalConnected);
                        if (TryNumber(properties, "TimeRemaining", out var remaining) && remaining < 65535)
                        {
                            minutes = remaining;
                        }

                        found = true;
                    }
                }
                finally
                {
                    CFRelease(properties);
                }
            });

            percent = p;
            charging = isCharging;
            onAc = externalConnected;
            timeRemainingMinutes = minutes;
            return found;
        }

        // Byte counters of every interface that is up and not loopback. The counters are 32-bit and wrap.
        public static List<(String Name, UInt32 In, UInt32 Out)> ReadInterfaceBytes()
        {
            var result = new List<(String, UInt32, UInt32)>();
            if (getifaddrs(out var head) != 0)
            {
                return result;
            }

            try
            {
                for (var entry = head; entry != IntPtr.Zero; entry = Marshal.ReadIntPtr(entry, IfaNext))
                {
                    var address = Marshal.ReadIntPtr(entry, IfaAddr);
                    if (address == IntPtr.Zero || Marshal.ReadByte(address, SockaddrFamily) != AfLink)
                    {
                        continue;
                    }

                    var flags = unchecked((UInt32)Marshal.ReadInt32(entry, IfaFlags));
                    var data = Marshal.ReadIntPtr(entry, IfaData);
                    if ((flags & IffUp) == 0 || (flags & IffLoopback) != 0 || data == IntPtr.Zero)
                    {
                        continue;
                    }

                    var name = Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(entry, IfaName)) ?? String.Empty;
                    result.Add((name, unchecked((UInt32)Marshal.ReadInt32(data, IfiIbytes)), unchecked((UInt32)Marshal.ReadInt32(data, IfiObytes))));
                }
            }
            finally
            {
                freeifaddrs(head);
            }

            return result;
        }

        // Visits every service of the given IORegistry class. The handle is released after each visit.
        private static void ForEachService(String className, Action<UInt32> visit)
        {
            var matching = IOServiceMatching(className);
            if (matching == IntPtr.Zero)
            {
                return;
            }

            // IOServiceGetMatchingServices consumes the matching dictionary.
            if (IOServiceGetMatchingServices(0, matching, out var iterator) != KernSuccess)
            {
                return;
            }

            try
            {
                UInt32 service;
                while ((service = IOIteratorNext(iterator)) != 0)
                {
                    try
                    {
                        visit(service);
                    }
                    finally
                    {
                        IOObjectRelease(service);
                    }
                }
            }
            finally
            {
                IOObjectRelease(iterator);
            }
        }

        // The caller owns the returned dictionary and must CFRelease it.
        private static IntPtr CopyProperties(UInt32 service)
            => IORegistryEntryCreateCFProperties(service, out var properties, IntPtr.Zero, 0) == KernSuccess ? properties : IntPtr.Zero;

        // Borrowed reference: the value lives as long as the dictionary it came from.
        private static IntPtr ValueOf(IntPtr dictionary, String key)
        {
            if (dictionary == IntPtr.Zero || CFGetTypeID(dictionary) != CFDictionaryGetTypeID())
            {
                return IntPtr.Zero;
            }

            return CFDictionaryGetValue(dictionary, Key(key));
        }

        private static Boolean TryNumber(IntPtr dictionary, String key, out Int64 value)
        {
            value = 0;
            var number = ValueOf(dictionary, key);
            return number != IntPtr.Zero
                && CFGetTypeID(number) == CFNumberGetTypeID()
                && CFNumberGetValue(number, CFNumberSInt64Type, out value);
        }

        private static Boolean TryBoolean(IntPtr dictionary, String key, out Boolean value)
        {
            value = false;
            var boolean = ValueOf(dictionary, key);
            if (boolean == IntPtr.Zero || CFGetTypeID(boolean) != CFBooleanGetTypeID())
            {
                return false;
            }

            value = CFBooleanGetValue(boolean);
            return true;
        }

        // CFString keys are created once per name and kept for the life of the process.
        private static IntPtr Key(String name)
        {
            lock (KeyLock)
            {
                if (!Keys.TryGetValue(name, out var key))
                {
                    key = CFStringCreateWithCString(IntPtr.Zero, name, CFStringEncodingUTF8);
                    Keys[name] = key;
                }

                return key;
            }
        }

        private static UInt64 ReadSysctlUInt64(String name)
        {
            // A zeroed 8-byte buffer reads both 32-bit and 64-bit sysctls correctly (little-endian).
            Int64 value = 0;
            var length = new UIntPtr(sizeof(Int64));
            if (sysctlbyname(name, ref value, ref length, IntPtr.Zero, UIntPtr.Zero) != 0)
            {
                return 0;
            }

            return (UInt64)value;
        }
    }
}
