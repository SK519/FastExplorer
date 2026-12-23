using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        private const ushort UsageScanTime = 0x56;
        private const ushort UsageX = 0x30;
        private const ushort UsageY = 0x31;

        private const double HorizontalThresholdRatio = 0.06;      // 動いている2本指の平均でタッチパッド幅の 6%
        private const double MinPerFingerHorizontalRatio = 0.02;   // 動いている各指とも同じ横方向に幅の 2% 以上移動必須
        private const double ActiveMoveRatio = 0.02;               // この割合（幅/高さの 2%）以上動いた指を「動いている指」とみなす
        private const double VerticalSuppressRatio = 0.04;         // 縦に 4% 以上動いたら縦スクロール扱い
        private const double HorizontalDominanceFactor = 1.3;      // |dx| > |dy| * 1.3
        private const double FrameGapResetMs = 150;                // OS に奪われた／フォーカス喪失で離脱フレームが落ちた際のリセット閾値
        private const double MultiFingerWheelHoldMs = 300;         // 3本以上同時移動直後の慣性ホイール抑止時間
        private const double NonParallelWheelHoldMs = 250;         // 片指静止／逆方向検出直後のホイール抑止時間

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
            public ushort ScanTimeLinkCollection;
            public bool HasScanTime;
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

        private sealed class TrackedContact
        {
            public uint Id;
            public int StartX;
            public int StartY;
            public int LastX;
            public int LastY;
            public bool SeenThisFrame;
        }

        private readonly Dictionary<nint, DeviceInfo?> _deviceCache = [];
        private readonly List<ContactSample> _frameContacts = new(8);
        private readonly List<TrackedContact> _trackedContacts = new(8);
        private int _expectedContactsInFrame;
        private int _frameReportedCount;
        private bool _frameHasScanTime;
        private uint _frameScanTime;
        private readonly ushort[] _usageScratch = new ushort[16];

        private bool _firedInGesture;
        private bool _suppressedAsVertical;
        private bool _suppressedAsMultiFingerMove;
        private long _lastInputTimestamp;
        private long _lastMultiFingerMoveTimestamp;
        private long _lastNonParallelSwipeTimestamp;
        private int _trackRangeX = 3000;
        private int _trackRangeY = 2000;
        private bool _registered;

        /// <summary>
        /// ウィンドウ非アクティブ化時など、離脱フレームが届かなくなるタイミングで内部状態を初期化する。
        /// </summary>
        public void ResetState()
        {
            ClearFrameState();
            _trackedContacts.Clear();
            _lastInputTimestamp = 0;
            ResetGestureFlags();
        }

        /// <summary>
        /// 3本指以上が同時に動いている操作や、平均移動量は閾値超だが逆方向移動となっている操作の
        /// 検出中（または直後）であれば、ホイール経路での誤発火を抑止する。
        /// </summary>
        public bool ShouldSuppressWheelNavigation()
        {
            long now = Stopwatch.GetTimestamp();

            if (_lastInputTimestamp != 0 &&
                Stopwatch.GetElapsedTime(_lastInputTimestamp, now).TotalMilliseconds >= FrameGapResetMs)
            {
                ClearFrameState();
                _trackedContacts.Clear();
                _lastInputTimestamp = 0;
                ResetGestureFlags();
            }

            if (_suppressedAsMultiFingerMove)
            {
                return true;
            }

            if (_lastMultiFingerMoveTimestamp != 0 &&
                Stopwatch.GetElapsedTime(_lastMultiFingerMoveTimestamp, now).TotalMilliseconds < MultiFingerWheelHoldMs)
            {
                return true;
            }

            if (_lastNonParallelSwipeTimestamp != 0 &&
                Stopwatch.GetElapsedTime(_lastNonParallelSwipeTimestamp, now).TotalMilliseconds < NonParallelWheelHoldMs)
            {
                return true;
            }

            return false;
        }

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

            long now = Stopwatch.GetTimestamp();

            // OS の 3本指ジェスチャー等で離脱フレームが欠落しても次回の 2本指操作を殺さないよう、
            // 入力が一定時間途絶えたら前のジェスチャー状態を破棄する。
            if (_lastInputTimestamp != 0 &&
                Stopwatch.GetElapsedTime(_lastInputTimestamp, now).TotalMilliseconds >= FrameGapResetMs)
            {
                ClearFrameState();
                _trackedContacts.Clear();
                ResetGestureFlags();
            }
            _lastInputTimestamp = now;

            bool hasScanTime = false;
            uint scanTime = 0;
            if (device.HasScanTime)
            {
                hasScanTime = HidP_GetUsageValue(
                    HidP_Input,
                    UsagePageDigitizers,
                    device.ScanTimeLinkCollection,
                    UsageScanTime,
                    out scanTime,
                    device.PreparsedData,
                    reportPtr,
                    reportLen) == HIDP_STATUS_SUCCESS;
            }

            if (contactCount > 0)
            {
                _frameContacts.Clear();
                _frameReportedCount = 0;
                _expectedContactsInFrame = (int)contactCount;
                _frameHasScanTime = hasScanTime;
                _frameScanTime = scanTime;
            }
            else if (_expectedContactsInFrame == 0)
            {
                // 継続レポートではない ContactCount == 0 は全指離脱／アイドル状態
                ClearFrameState();
                _trackedContacts.Clear();
                ResetGestureFlags();
                return TouchpadSwipeDirection.None;
            }
            else if (hasScanTime && _frameHasScanTime && scanTime != _frameScanTime)
            {
                // ScanTime が変わっていたら別フレーム混入なので破棄
                ClearFrameState();
                _trackedContacts.Clear();
                ResetGestureFlags();
                return TouchpadSwipeDirection.None;
            }

            int rangeX = 0;
            int rangeY = 0;
            int reportActiveCount = 0;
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

                reportActiveCount++;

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
                AddOrUpdateFrameContact(contactId, (int)xVal, (int)yVal);
            }

            if (device.FingerSlots.Count == 1)
            {
                _frameReportedCount++;
                if (_expectedContactsInFrame > 0 && _frameReportedCount < _expectedContactsInFrame)
                {
                    return TouchpadSwipeDirection.None;
                }
            }
            else
            {
                _frameReportedCount += reportActiveCount;
                // マルチスロットで全スロットがアクティブかつ期待件数未達の場合のみ継続レポートを待つ。
                // 空きスロットがある場合（リフト通知が TipSwitch=0 で含まれた場合など）はこのフレームで確定させる。
                if (_expectedContactsInFrame > 0 &&
                    _frameContacts.Count < _expectedContactsInFrame &&
                    reportActiveCount >= device.FingerSlots.Count)
                {
                    return TouchpadSwipeDirection.None;
                }
            }

            // フレーム確定：全コンタクトの開始位置／現在位置を更新してからフレームバッファをクリア
            UpdateTrackedContacts(rangeX, rangeY);
            ClearFrameState();

            if (_trackedContacts.Count < 2)
            {
                ResetGestureFlags();
                return TouchpadSwipeDirection.None;
            }

            if (_firedInGesture || _suppressedAsVertical)
            {
                return TouchpadSwipeDirection.None;
            }

            if (_suppressedAsMultiFingerMove)
            {
                _lastMultiFingerMoveTimestamp = now;
                return TouchpadSwipeDirection.None;
            }

            // 複数本タップしていても「実際に動いている指の本数」で判定する。
            // 3本以上が動いていれば OS のウィンドウ操作と競合させないため抑制し、
            // ちょうど2本だけが同じ横方向に動いていれば2本指水平スワイプとして扱う。
            double activeThresholdX = _trackRangeX * ActiveMoveRatio;
            double activeThresholdY = _trackRangeY * ActiveMoveRatio;
            int movingCount = 0;
            double dx0 = 0, dy0 = 0, dx1 = 0, dy1 = 0;

            for (int i = 0; i < _trackedContacts.Count; i++)
            {
                var c = _trackedContacts[i];
                double dx = c.LastX - c.StartX;
                double dy = c.LastY - c.StartY;
                if (Math.Abs(dx) >= activeThresholdX || Math.Abs(dy) >= activeThresholdY)
                {
                    if (movingCount == 0)
                    {
                        dx0 = dx;
                        dy0 = dy;
                    }
                    else if (movingCount == 1)
                    {
                        dx1 = dx;
                        dy1 = dy;
                    }
                    movingCount++;
                }
            }

            if (movingCount >= 3)
            {
                _suppressedAsMultiFingerMove = true;
                _lastMultiFingerMoveTimestamp = now;
                return TouchpadSwipeDirection.None;
            }

            if (movingCount != 2)
            {
                return TouchpadSwipeDirection.None;
            }

            double avgDx = (dx0 + dx1) * 0.5;
            double avgDy = (dy0 + dy1) * 0.5;
            double absAvgDx = Math.Abs(avgDx);
            double absAvgDy = Math.Abs(avgDy);

            if (absAvgDy >= _trackRangeY * VerticalSuppressRatio && absAvgDy > absAvgDx * 0.9)
            {
                _suppressedAsVertical = true;
                return TouchpadSwipeDirection.None;
            }

            double thresholdX = _trackRangeX * HorizontalThresholdRatio;
            if (absAvgDx >= thresholdX && absAvgDx > absAvgDy * HorizontalDominanceFactor)
            {
                bool sameHorizontalDirection = (dx0 > 0 && dx1 > 0) || (dx0 < 0 && dx1 < 0);
                double minFingerX = _trackRangeX * MinPerFingerHorizontalRatio;
                if (sameHorizontalDirection && Math.Min(Math.Abs(dx0), Math.Abs(dx1)) >= minFingerX)
                {
                    _firedInGesture = true;
                    return avgDx > 0 ? TouchpadSwipeDirection.Right : TouchpadSwipeDirection.Left;
                }

                // 逆方向移動（ピンチ等）は発火させずホイール経路も抑止
                _lastNonParallelSwipeTimestamp = now;
            }

            return TouchpadSwipeDirection.None;
        }

        private void UpdateTrackedContacts(int rangeX, int rangeY)
        {
            if (rangeX > 0) _trackRangeX = rangeX;
            if (rangeY > 0) _trackRangeY = rangeY;

            for (int i = 0; i < _trackedContacts.Count; i++)
            {
                _trackedContacts[i].SeenThisFrame = false;
            }

            for (int i = 0; i < _frameContacts.Count; i++)
            {
                var sample = _frameContacts[i];
                bool found = false;
                for (int j = 0; j < _trackedContacts.Count; j++)
                {
                    var tc = _trackedContacts[j];
                    if (tc.Id == sample.Id)
                    {
                        tc.LastX = sample.X;
                        tc.LastY = sample.Y;
                        tc.SeenThisFrame = true;
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    _trackedContacts.Add(new TrackedContact
                    {
                        Id = sample.Id,
                        StartX = sample.X,
                        StartY = sample.Y,
                        LastX = sample.X,
                        LastY = sample.Y,
                        SeenThisFrame = true
                    });
                }
            }

            for (int i = _trackedContacts.Count - 1; i >= 0; i--)
            {
                if (!_trackedContacts[i].SeenThisFrame)
                {
                    _trackedContacts.RemoveAt(i);
                }
            }
        }

        private void AddOrUpdateFrameContact(uint id, int x, int y)
        {
            for (int i = 0; i < _frameContacts.Count; i++)
            {
                if (_frameContacts[i].Id == id)
                {
                    _frameContacts[i] = new ContactSample { Id = id, X = x, Y = y };
                    return;
                }
            }
            _frameContacts.Add(new ContactSample { Id = id, X = x, Y = y });
        }

        private void ClearFrameState()
        {
            _frameContacts.Clear();
            _expectedContactsInFrame = 0;
            _frameReportedCount = 0;
            _frameHasScanTime = false;
        }

        private void ResetGestureFlags()
        {
            _firedInGesture = false;
            _suppressedAsVertical = false;
            _suppressedAsMultiFingerMove = false;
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
                        else if (c.UsagePage == UsagePageDigitizers && c.UsageMin == UsageScanTime)
                        {
                            info.HasScanTime = true;
                            info.ScanTimeLinkCollection = c.LinkCollection;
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
