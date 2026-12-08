using System;
using System.Collections.Concurrent;
using Windows.Devices.Bluetooth;
using Windows.Media;

// Compiled with csc against the WinRT metadata: Windows PowerShell 5.1 cannot subscribe to WinRT events itself.
namespace KgBt
{
    public static class SmtcButtons
    {
        public static readonly ConcurrentQueue<string> Queue = new ConcurrentQueue<string>();

        public static void Hook(object controls)
        {
            string ignored;
            while (Queue.TryDequeue(out ignored)) { }
            var smtc = (SystemMediaTransportControls)controls;
            smtc.ButtonPressed += (sender, e) => Queue.Enqueue(e.Button.ToString());
        }
    }

    // Holds one BluetoothDevice for the whole run and follows its connection events,
    // instead of re-resolving the device every few seconds (that call can stall for 10 s+).
    public static class BtWatch
    {
        static BluetoothDevice device;
        static volatile int state = -1;
        public static string Name { get; private set; }

        public static void Attach(object dev)
        {
            var old = device;
            var d = (BluetoothDevice)dev;
            device = d;
            Name = d.Name;
            state = d.ConnectionStatus == BluetoothConnectionStatus.Connected ? 1 : 0;
            d.ConnectionStatusChanged += (s, e) => { if (s == device) state = s.ConnectionStatus == BluetoothConnectionStatus.Connected ? 1 : 0; };
            if (old != null && old != d) { try { old.Dispose(); } catch { } }
        }

        // 1 connected, 0 disconnected, -1 no usable device (caller re-resolves it)
        public static int State
        {
            get
            {
                var d = device;
                if (d == null) return -1;
                try { state = d.ConnectionStatus == BluetoothConnectionStatus.Connected ? 1 : 0; return state; }
                catch { device = null; return -1; }
            }
        }
    }
}
