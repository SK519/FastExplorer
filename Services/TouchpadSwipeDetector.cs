using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace FastExplorer.Services
{
    public enum TouchpadSwipeDirection
    {
        None = 0,
        Left = 1,  // 2本指を左へスワイプ (進む)
        Right = 2  // 2本指を右へスワイプ (戻る)
    }

    /// <summary>
    /// Windows Precision Touchpad の標準 HID Raw Input (Usage Page 0x0D / Usage 0x05) を
    /// hid.dll で解析し、WinUI 3 の DirectManipulation に消費されない 2 本指水平スワイプを検出する。
    /// dwFlags = 0 で登録するため、フォアグラウンドウィンドウのときのみ OS から WM_INPUT が届く。
    /// </summary>
    public sealed class TouchpadSwipeDetector : IDisposable
    {
        public const uint WM_INPUT = 0x00FF;

        private const uint RID_INPUT = 0x10000003;
        private const uint RIM_TYPEHID = 2;
        private const uint RIDI_PREPARSEDDATA = 0x20000005;
        private const int HIDP_STATUS_SUCCESS = 0x00110000;
        private const int HidP_Input = 0;

        private const ushort UsagePageGenericDesktop = 0x01;
        private const ushort UsagePageDigitizers = 0x0D;
        private const ushort UsageTouchPad = 0x05;
        private const ushort UsageFinger = 0x22;
        private const ushort UsageTipSwitch = 0x42;
        private const ushort UsageContactId = 0x51;
        private const ushort UsageContactCount = 0x54;
        private const ushort UsageX = 0x30;
        private const ushort UsageY = 0x31;

        private const double HorizontalThresholdRatio = 0.06;   // タッチパッド幅の 6%
        private const double VerticalSuppressRatio = 0.04;      // 縦に 4% 以上動いたら縦スクロール扱い
        private const double HorizontalDominanceFactor = 1.3;   // |dx| > |dy| * 1.3

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public nint hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public nint hDevice;
            public nint wParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_CAPS
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
            public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_VALUE_CAPS
        {
            public ushort UsagePage;
            public byte ReportID;
            public byte IsAlias;
            public ushort BitField;
            public ushort LinkCollection;
            public ushort LinkUsage;
            public ushort LinkUsagePage;
            public byte IsRange;
            public byte IsStringRange;
            public byte IsDesignatorRange;
            public byte IsAbsolute;
            public byte HasNull;
            public byte Reserved;
            public ushort BitSize;
            public ushort ReportCount;
            public ushort Reserved2_0, Reserved2_1, Reserved2_2, Reserved2_3, Reserved2_4;
            public uint UnitsExp;
            public uint Units;
            public int LogicalMin;
            public int LogicalMax;
            public int PhysicalMin;
            public int PhysicalMax;
            public ushort UsageMin;
            public ushort UsageMax;
            public ushort StringMin;
            public ushort StringMax;
            public ushort DesignatorMin;
            public ushort DesignatorMax;
            public ushort DataIndexMin;
            public ushort DataIndexMax;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_BUTTON_CAPS
        {
            public ushort UsagePage;
            public byte ReportID;
            public byte IsAlias;
            public ushort BitField;
            public ushort LinkCollection;
            public ushort LinkUsage;
            public ushort LinkUsagePage;
            public byte IsRange;
            public byte IsStringRange;
            public byte IsDesignatorRange;
            public byte IsAbsolute;
            public uint Reserved0, Reserved1, Reserved2, Reserved3, Reserved4, Reserved5, Reserved6, Reserved7, Reserved8, Reserved9;
            public ushort UsageMin;
            public ushort UsageMax;
            public ushort StringMin;
            public ushort StringMax;
            public ushort DesignatorMin;
            public ushort DesignatorMax;
            public ushort DataIndexMin;
            public ushort DataIndexMax;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

        [DllImport("user32.dll")]
        private static extern uint GetRawInputData(nint hRawInput, uint uiCommand, nint pData, ref uint pcbSize, uint cbSizeHeader);

        [DllImport("user32.dll")]
        private static extern uint GetRawInputDeviceInfoW(nint hDevice, uint uiCommand, nint pData, ref uint pcbSize);

        [DllImport("hid.dll")]
        private static extern int HidP_GetCaps(nint preparsedData, out HIDP_CAPS caps);

        [DllImport("hid.dll")]
        private static extern int HidP_GetValueCaps(int reportType, [Out] HIDP_VALUE_CAPS[] valueCaps, ref ushort valueCapsLength, nint preparsedData);

        [DllImport("hid.dll")]
        private static extern int HidP_GetButtonCaps(int reportType, [Out] HIDP_BUTTON_CAPS[] buttonCaps, ref ushort buttonCapsLength, nint preparsedData);

        [DllImport("hid.dll")]
        private static extern int HidP_GetUsageValue(
            int reportType,
            ushort usagePage,
            ushort linkCollection,
            ushort usage,
            out uint usageValue,
            nint preparsedData,
            nint report,
            uint reportLength);

        [DllImport("hid.dll")]
        private static extern int HidP_GetUsages(
            int reportType,
            ushort usagePage,
            ushort linkCollection,
            [Out] ushort[] usageList,
            ref uint usageLength,
            nint preparsedData,
            nint report,
            uint reportLength);

        private sealed class FingerSlot
        {
            public ushort LinkCollection;
            public bool HasTipSwitch;
            public bool HasContactId;
            public bool HasX;
            public bool HasY;
            public int RangeX;
            public int RangeY;
        }

        private sealed class DeviceInfo : IDisposable
        {
            public nint PreparsedData;
            public byte ReportId;
            public ushort ContactCountLinkCollection;
            public bool HasContactCount;
            public readonly List<FingerSlot> FingerSlots = [];

            public void Dispose()
            {
                if (PreparsedData != nint.Zero)
                {
                    Marshal.FreeHGlobal(PreparsedData);
                    PreparsedData = nint.Zero;
                }
            }
        }

        private struct ContactSample
        {
            public uint Id;
            public int X;
            public int Y;
        }

        private readonly Dictionary<nint, DeviceInfo?> _deviceCache = [];
        private readonly List<ContactSample> _frameContacts = new(8);
        private int _expectedContactsInFrame;
        private readonly ushort[] _usageScratch = new ushort[16];

        private bool _trackingTwoFingers;
        private bool _firedInGesture;
        private bool _suppressedAsVertical;
        private bool _sawThreeOrMore;
        private uint _trackId0;
        private uint _trackId1;
        private double _startAvgX;
        private double _startAvgY;
        private int _trackRangeX;
        private int _trackRangeY;
        private bool _registered;

        public bool Register(nint hwnd)
        {
            if (hwnd == nint.Zero) return false;
            var rids = new[]
            {
                new RAWINPUTDEVICE
                {
                    usUsagePage = UsagePageDigitizers,
                    usUsage = UsageTouchPad,
                    dwFlags = 0, // フォアグラウンドウィンドウ時のみ受信（グローバル負荷ゼロ）
                    hwndTarget = hwnd
                }
            };
            _registered = RegisterRawInputDevices(rids, (uint)rids.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            return _registered;
        }

        public TouchpadSwipeDirection ProcessWmInput(nint hRawInput)
        {
            if (!_registered || hRawInput == nint.Zero) return TouchpadSwipeDirection.None;

            uint headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
            uint size = 0;
            if (GetRawInputData(hRawInput, RID_INPUT, nint.Zero, ref size, headerSize) != 0 || size <= headerSize + 8)
            {
                return TouchpadSwipeDirection.None;
            }

            nint buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GetRawInputData(hRawInput, RID_INPUT, buf, ref size, headerSize) != size)
                {
                    return TouchpadSwipeDirection.None;
                }

                var header = Marshal.PtrToStructure<RAWINPUTHEADER>(buf);
                if (header.dwType != RIM_TYPEHID)
                {
                    return TouchpadSwipeDirection.None;
                }

                var device = GetOrCreateDeviceInfo(header.hDevice);
                if (device == null || !device.HasContactCount || device.FingerSlots.Count == 0)
                {
                    return TouchpadSwipeDirection.None;
                }

                uint dwSizeHid = (uint)Marshal.ReadInt32(buf, (int)headerSize);
                uint dwCount = (uint)Marshal.ReadInt32(buf, (int)headerSize + 4);
                if (dwSizeHid == 0 || dwCount == 0)
                {
                    return TouchpadSwipeDirection.None;
                }

                int rawDataOffset = (int)headerSize + 8;
                TouchpadSwipeDirection detected = TouchpadSwipeDirection.None;

                for (uint r = 0; r < dwCount; r++)
                {
                    int reportOffset = rawDataOffset + (int)(r * dwSizeHid);
                    if (reportOffset + dwSizeHid > size) break;

                    nint reportPtr = nint.Add(buf, reportOffset);
                    byte reportId = Marshal.ReadByte(reportPtr);
                    if (device.ReportId != 0 && reportId != device.ReportId) continue;

                    var dir = ProcessSingleReport(device, reportPtr, dwSizeHid);
                    if (dir != TouchpadSwipeDirection.None)
                    {
                        detected = dir;
                    }
                }

                return detected;
            }
            catch
            {
                return TouchpadSwipeDirection.None;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        private TouchpadSwipeDirection ProcessSingleReport(DeviceInfo device, nint reportPtr, uint reportLen)
        {
            if (HidP_GetUsageValue(
                    HidP_Input,
                    UsagePageDigitizers,
                    device.ContactCountLinkCollection,
                    UsageContactCount,
                    out uint contactCount,
                    device.PreparsedData,
                    reportPtr,
                    reportLen) != HIDP_STATUS_SUCCESS)
            {
                return TouchpadSwipeDirection.None;
            }

            if (contactCount > 0)
            {
                _frameContacts.Clear();
                _expectedContactsInFrame = (int)contactCount;
            }

            int rangeX = 0;
            int rangeY = 0;
            for (int i = 0; i < device.FingerSlots.Count; i++)
            {
                var slot = device.FingerSlots[i];
                if (!slot.HasX || !slot.HasY) continue;

                // Tip Switch が定義されている機種では、接触中の指のみカウント
                bool tipDown = true;
                if (slot.HasTipSwitch)
                {
                    uint usageCount = (uint)_usageScratch.Length;
                    if (HidP_GetUsages(
                            HidP_Input,
                            UsagePageDigitizers,
                            slot.LinkCollection,
                            _usageScratch,
                            ref usageCount,
                            device.PreparsedData,
                            reportPtr,
                            reportLen) == HIDP_STATUS_SUCCESS)
                    {
                        tipDown = false;
                        for (uint u = 0; u < usageCount; u++)
                        {
                            if (_usageScratch[u] == UsageTipSwitch)
                            {
                                tipDown = true;
                                break;
                            }
                        }
                    }
                }

                if (!tipDown) continue;

                uint contactId = (uint)i;
                if (slot.HasContactId)
                {
                    if (HidP_GetUsageValue(
                            HidP_Input,
                            UsagePageDigitizers,
                            slot.LinkCollection,
                            UsageContactId,
                            out uint cid,
                            device.PreparsedData,
                            reportPtr,
                            reportLen) == HIDP_STATUS_SUCCESS)
                    {
                        contactId = cid;
                    }
                }

                if (HidP_GetUsageValue(
                        HidP_Input,
                        UsagePageGenericDesktop,
                        slot.LinkCollection,
                        UsageX,
                        out uint xVal,
                        device.PreparsedData,
                        reportPtr,
                        reportLen) != HIDP_STATUS_SUCCESS)
                {
                    continue;
                }

                if (HidP_GetUsageValue(
                        HidP_Input,
                        UsagePageGenericDesktop,
                        slot.LinkCollection,
                        UsageY,
                        out uint yVal,
                        device.PreparsedData,
                        reportPtr,
                        reportLen) != HIDP_STATUS_SUCCESS)
                {
                    continue;
                }

                rangeX = Math.Max(rangeX, slot.RangeX);
                rangeY = Math.Max(rangeY, slot.RangeY);
                _frameContacts.Add(new ContactSample { Id = contactId, X = (int)xVal, Y = (int)yVal });
            }

            // 複数レポートに分割されたフレームが揃うまで待つ
            if (_expectedContactsInFrame > 0 && _frameContacts.Count < _expectedContactsInFrame)
            {
                return TouchpadSwipeDirection.None;
            }

            int totalActive = _frameContacts.Count;
            _expectedContactsInFrame = 0;

            if (totalActive >= 3)
            {
                _sawThreeOrMore = true;
                ResetTracking();
                return TouchpadSwipeDirection.None;
            }

            if (totalActive < 2)
            {
                _sawThreeOrMore = false;
                ResetTracking();
                return TouchpadSwipeDirection.None;
            }

            if (_sawThreeOrMore)
            {
                return TouchpadSwipeDirection.None;
            }

            var c0 = _frameContacts[0];
            var c1 = _frameContacts[1];
            uint id0 = c0.Id <= c1.Id ? c0.Id : c1.Id;
            uint id1 = c0.Id <= c1.Id ? c1.Id : c0.Id;
            double avgX = (c0.X + c1.X) * 0.5;
            double avgY = (c0.Y + c1.Y) * 0.5;

            if (!_trackingTwoFingers || id0 != _trackId0 || id1 != _trackId1)
            {
                _trackingTwoFingers = true;
                _firedInGesture = false;
                _suppressedAsVertical = false;
                _trackId0 = id0;
                _trackId1 = id1;
                _startAvgX = avgX;
                _startAvgY = avgY;
                _trackRangeX = rangeX > 0 ? rangeX : 3000;
                _trackRangeY = rangeY > 0 ? rangeY : 2000;
                return TouchpadSwipeDirection.None;
            }

            if (_firedInGesture || _suppressedAsVertical)
            {
                return TouchpadSwipeDirection.None;
            }

            double dx = avgX - _startAvgX;
            double dy = avgY - _startAvgY;
            double absDx = Math.Abs(dx);
            double absDy = Math.Abs(dy);

            if (absDy >= _trackRangeY * VerticalSuppressRatio && absDy > absDx * 0.9)
            {
                _suppressedAsVertical = true;
                return TouchpadSwipeDirection.None;
            }

            double thresholdX = _trackRangeX * HorizontalThresholdRatio;
            if (absDx >= thresholdX && absDx > absDy * HorizontalDominanceFactor)
            {
                _firedInGesture = true;
                return dx > 0 ? TouchpadSwipeDirection.Right : TouchpadSwipeDirection.Left;
            }

            return TouchpadSwipeDirection.None;
        }

        private void ResetTracking()
        {
            _trackingTwoFingers = false;
            _firedInGesture = false;
            _suppressedAsVertical = false;
        }

        private DeviceInfo? GetOrCreateDeviceInfo(nint hDevice)
        {
            if (_deviceCache.TryGetValue(hDevice, out var cached))
            {
                return cached;
            }

            uint ppSize = 0;
            if (GetRawInputDeviceInfoW(hDevice, RIDI_PREPARSEDDATA, nint.Zero, ref ppSize) != 0 || ppSize == 0)
            {
                _deviceCache[hDevice] = null;
                return null;
            }

            nint ppData = Marshal.AllocHGlobal((int)ppSize);
            if (GetRawInputDeviceInfoW(hDevice, RIDI_PREPARSEDDATA, ppData, ref ppSize) != ppSize)
            {
                Marshal.FreeHGlobal(ppData);
                _deviceCache[hDevice] = null;
                return null;
            }

            if (HidP_GetCaps(ppData, out var caps) != HIDP_STATUS_SUCCESS)
            {
                Marshal.FreeHGlobal(ppData);
                _deviceCache[hDevice] = null;
                return null;
            }

            var info = new DeviceInfo { PreparsedData = ppData };
            var slotMap = new Dictionary<ushort, FingerSlot>();

            if (caps.NumberInputValueCaps > 0)
            {
                ushort vLen = caps.NumberInputValueCaps;
                var vCaps = new HIDP_VALUE_CAPS[vLen];
                if (HidP_GetValueCaps(HidP_Input, vCaps, ref vLen, ppData) == HIDP_STATUS_SUCCESS)
                {
                    for (int i = 0; i < vLen; i++)
                    {
                        var c = vCaps[i];
                        if (c.UsagePage == UsagePageDigitizers && c.UsageMin == UsageContactCount)
                        {
                            info.HasContactCount = true;
                            info.ContactCountLinkCollection = c.LinkCollection;
                            if (info.ReportId == 0) info.ReportId = c.ReportID;
                        }
                        else if (c.LinkUsagePage == UsagePageDigitizers && c.LinkUsage == UsageFinger)
                        {
                            if (!slotMap.TryGetValue(c.LinkCollection, out var slot))
                            {
                                slot = new FingerSlot { LinkCollection = c.LinkCollection };
                                slotMap[c.LinkCollection] = slot;
                            }

                            int range = c.LogicalMax > c.LogicalMin ? (c.LogicalMax - c.LogicalMin) : 0;
                            if (c.UsagePage == UsagePageDigitizers && c.UsageMin == UsageContactId)
                            {
                                slot.HasContactId = true;
                            }
                            else if (c.UsagePage == UsagePageGenericDesktop && c.UsageMin == UsageX)
                            {
                                slot.HasX = true;
                                slot.RangeX = range;
                            }
                            else if (c.UsagePage == UsagePageGenericDesktop && c.UsageMin == UsageY)
                            {
                                slot.HasY = true;
                                slot.RangeY = range;
                            }
                        }
                    }
                }
            }

            if (caps.NumberInputButtonCaps > 0)
            {
                ushort bLen = caps.NumberInputButtonCaps;
                var bCaps = new HIDP_BUTTON_CAPS[bLen];
                if (HidP_GetButtonCaps(HidP_Input, bCaps, ref bLen, ppData) == HIDP_STATUS_SUCCESS)
                {
                    for (int i = 0; i < bLen; i++)
                    {
                        var b = bCaps[i];
                        if (b.UsagePage == UsagePageDigitizers &&
                            b.UsageMin <= UsageTipSwitch && UsageTipSwitch <= b.UsageMax &&
                            slotMap.TryGetValue(b.LinkCollection, out var slot))
                        {
                            slot.HasTipSwitch = true;
                        }
                    }
                }
            }

            foreach (var slot in slotMap.Values)
            {
                if (slot.HasX && slot.HasY)
                {
                    info.FingerSlots.Add(slot);
                }
            }

            if (!info.HasContactCount || info.FingerSlots.Count == 0)
            {
                info.Dispose();
                _deviceCache[hDevice] = null;
                return null;
            }

            _deviceCache[hDevice] = info;
            return info;
        }

        public void Dispose()
        {
            foreach (var kv in _deviceCache)
            {
                kv.Value?.Dispose();
            }
            _deviceCache.Clear();
        }
    }
}
