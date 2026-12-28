namespace Loupedeck.HardwareMonitorPlugin
{
    using System;
    using System.Runtime.InteropServices;
    using System.Text;

    internal sealed class ThermalReading
    {
        // Hottest CPU die sensor, or null if none reported a value.
        public Double? CpuDieMaxC { get; set; }

        // SSD controller temperature, or null.
        public Double? SsdC { get; set; }
    }

    // Die and SSD temperatures from the IOKit HID event system, which answers without root.
    // Sensors seen on Apple Silicon: "PMU tdie1..N" (CPU die), "PMU tdev*" (device), "PMU tcal", "gas gauge battery",
    // and "NAND CH0 temp" (SSD). No sensor is identifiable as the GPU, so no GPU temperature is read.
    internal static class MacosThermal
    {
        private const String IOKitFramework = "/System/Library/Frameworks/IOKit.framework/IOKit";
        private const String CoreFoundationFramework = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

        private const UInt32 CFStringEncodingUTF8 = 0x08000100;
        private const Int32 CFNumberSInt32Type = 3;
        private const Int32 SensorUsagePage = 0xff00;
        private const Int32 TemperatureSensorUsage = 5;
        private const Int64 TemperatureEventType = 15;
        private const String CpuSensorPrefix = "PMU tdie";
        private const String SsdSensorName = "NAND CH0 temp";

        // Plausible range for a Mac sensor; anything outside it is treated as no reading.
        private const Double MinPlausibleC = -40.0;
        private const Double MaxPlausibleC = 150.0;

        private static readonly Object Lock = new();
        private static Boolean _initialized;
        private static IntPtr _client;
        private static IntPtr _productKey;
        private static IntPtr _temperatureField;

        [DllImport(IOKitFramework)]
        private static extern IntPtr IOHIDEventSystemClientCreate(IntPtr allocator);

        [DllImport(IOKitFramework)]
        private static extern void IOHIDEventSystemClientSetMatching(IntPtr client, IntPtr matching);

        [DllImport(IOKitFramework)]
        private static extern IntPtr IOHIDEventSystemClientCopyServices(IntPtr client);

        [DllImport(IOKitFramework)]
        private static extern IntPtr IOHIDServiceClientCopyProperty(IntPtr service, IntPtr key);

        [DllImport(IOKitFramework)]
        private static extern IntPtr IOHIDServiceClientCopyEvent(IntPtr service, Int64 type, Int32 options, Int64 timestamp);

        [DllImport(IOKitFramework)]
        private static extern Double IOHIDEventGetFloatValue(IntPtr evt, IntPtr field);

        [DllImport(CoreFoundationFramework)]
        private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, String cString, UInt32 encoding);

        [DllImport(CoreFoundationFramework)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern Boolean CFStringGetCString(IntPtr theString, Byte[] buffer, Int64 bufferSize, UInt32 encoding);

        [DllImport(CoreFoundationFramework)]
        private static extern IntPtr CFDictionaryCreateMutable(IntPtr allocator, Int64 capacity, IntPtr keyCallBacks, IntPtr valueCallBacks);

        [DllImport(CoreFoundationFramework)]
        private static extern void CFDictionarySetValue(IntPtr dictionary, IntPtr key, IntPtr value);

        [DllImport(CoreFoundationFramework)]
        private static extern IntPtr CFNumberCreate(IntPtr allocator, Int32 type, ref Int32 value);

        [DllImport(CoreFoundationFramework)]
        private static extern Int64 CFArrayGetCount(IntPtr array);

        [DllImport(CoreFoundationFramework)]
        private static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, Int64 index);

        [DllImport(CoreFoundationFramework)]
        private static extern void CFRelease(IntPtr cf);

        // Null when the HID event system is unavailable. Otherwise the readings found; each may be null.
        public static ThermalReading Read()
        {
            lock (Lock)
            {
                if (!EnsureClient())
                {
                    return null;
                }

                var reading = new ThermalReading();
                var services = IOHIDEventSystemClientCopyServices(_client);
                if (services == IntPtr.Zero)
                {
                    return reading;
                }

                try
                {
                    var count = CFArrayGetCount(services);
                    for (Int64 i = 0; i < count; i++)
                    {
                        // Borrowed from the array; not released here.
                        var service = CFArrayGetValueAtIndex(services, i);
                        var name = ProductName(service);
                        if (name == null)
                        {
                            continue;
                        }

                        var isCpu = name.StartsWith(CpuSensorPrefix, StringComparison.Ordinal);
                        var isSsd = name == SsdSensorName;
                        if (!isCpu && !isSsd)
                        {
                            continue;
                        }

                        var celsius = TemperatureOf(service);
                        if (!celsius.HasValue)
                        {
                            continue;
                        }

                        if (isCpu)
                        {
                            reading.CpuDieMaxC = Math.Max(reading.CpuDieMaxC ?? celsius.Value, celsius.Value);
                        }
                        else if (!reading.SsdC.HasValue)
                        {
                            reading.SsdC = celsius.Value;
                        }
                    }

                    return reading;
                }
                finally
                {
                    CFRelease(services);
                }
            }
        }

        // The client and its matching dictionary are created once and kept for the life of the process.
        private static Boolean EnsureClient()
        {
            if (_initialized)
            {
                return _client != IntPtr.Zero;
            }

            _initialized = true;
            _client = IOHIDEventSystemClientCreate(IntPtr.Zero);
            if (_client == IntPtr.Zero)
            {
                return false;
            }

            var page = SensorUsagePage;
            var usage = TemperatureSensorUsage;
            var matching = CFDictionaryCreateMutable(IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero);
            CFDictionarySetValue(matching, CFStringCreateWithCString(IntPtr.Zero, "PrimaryUsagePage", CFStringEncodingUTF8), CFNumberCreate(IntPtr.Zero, CFNumberSInt32Type, ref page));
            CFDictionarySetValue(matching, CFStringCreateWithCString(IntPtr.Zero, "PrimaryUsage", CFStringEncodingUTF8), CFNumberCreate(IntPtr.Zero, CFNumberSInt32Type, ref usage));
            IOHIDEventSystemClientSetMatching(_client, matching);

            _productKey = CFStringCreateWithCString(IntPtr.Zero, "Product", CFStringEncodingUTF8);
            _temperatureField = (IntPtr)(TemperatureEventType << 16);
            return true;
        }

        private static String ProductName(IntPtr service)
        {
            var name = IOHIDServiceClientCopyProperty(service, _productKey);
            if (name == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var buffer = new Byte[256];
                if (!CFStringGetCString(name, buffer, buffer.Length, CFStringEncodingUTF8))
                {
                    return null;
                }

                var length = Array.IndexOf(buffer, (Byte)0);
                return Encoding.UTF8.GetString(buffer, 0, length < 0 ? buffer.Length : length);
            }
            finally
            {
                CFRelease(name);
            }
        }

        private static Double? TemperatureOf(IntPtr service)
        {
            var evt = IOHIDServiceClientCopyEvent(service, TemperatureEventType, 0, 0);
            if (evt == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var celsius = IOHIDEventGetFloatValue(evt, _temperatureField);
                return Double.IsFinite(celsius) && celsius > MinPlausibleC && celsius < MaxPlausibleC ? celsius : (Double?)null;
            }
            finally
            {
                CFRelease(evt);
            }
        }
    }
}
