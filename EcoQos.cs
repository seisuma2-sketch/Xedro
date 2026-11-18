using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace _1210M14R10;

/// <summary>EcoQoS 適用結果 (UI 表示用)。</summary>
public readonly record struct EcoQosResult(
    bool PriorityApplied,
    bool ThrottlingApplied,
    bool AffinityApplied,
    ulong AffinityMask,
    bool HybridCpuDetected);

/// <summary>
/// Windows 11 EcoQoS (効率モード) と E コアアフィニティ固定 (仕様書 3.2 / 3.3)。
/// C# 自プロセスと Python ビジョンエンジンの双方に適用する。
/// </summary>
internal static unsafe class EcoQos
{
    /// <summary>自プロセスへ効率モード + IDLE_PRIORITY_CLASS + E コア固定を適用する。</summary>
    public static EcoQosResult ApplyToCurrentProcess()
    {
        return ApplyToHandle(NativeMethods.GetCurrentProcess(), true);
    }

    /// <summary>
    /// 指定プロセスハンドルへ EcoQoS を適用 / 解除する。
    /// enable=true: IDLE_PRIORITY_CLASS + EXECUTION_SPEED スロットリング + E コアアフィニティ。
    /// enable=false: NORMAL_PRIORITY_CLASS + スロットリング解除 (アフィニティは変更しない)。
    /// </summary>
    public static EcoQosResult ApplyToHandle(IntPtr hProcess, bool enable)
    {
        SetEcoMode(hProcess, enable, out bool priorityOk, out bool throttleOk);

        bool affinityOk = false;
        ulong mask = 0;
        bool hybrid = false;
        if (enable)
        {
            mask = ComputeEfficiencyCoreMask(hProcess, out hybrid);
            if (mask != 0)
            {
                affinityOk = NativeMethods.SetProcessAffinityMask(hProcess, (IntPtr)(long)mask);
                if (!affinityOk)
                {
                    Debug.WriteLine($"[ FAIL ] SetProcessAffinityMask error={Marshal.GetLastWin32Error()}");
                }
            }
        }

        return new EcoQosResult(priorityOk, throttleOk, affinityOk, mask, hybrid);
    }

    /// <summary>優先度クラスと EXECUTION_SPEED スロットリングだけを切り替える (アフィニティは変更しない)。</summary>
    private static void SetEcoMode(IntPtr hProcess, bool enable, out bool priorityOk, out bool throttleOk)
    {
        priorityOk = NativeMethods.SetPriorityClass(
            hProcess,
            enable ? NativeMethods.IDLE_PRIORITY_CLASS : NativeMethods.NORMAL_PRIORITY_CLASS);
        if (!priorityOk)
        {
            Debug.WriteLine($"[ FAIL ] SetPriorityClass error={Marshal.GetLastWin32Error()}");
        }

        var throttleState = new NativeMethods.PROCESS_POWER_THROTTLING_STATE
        {
            Version = NativeMethods.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = NativeMethods.PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = enable ? NativeMethods.PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0u,
        };
        throttleOk = NativeMethods.SetProcessInformation(
            hProcess,
            NativeMethods.ProcessPowerThrottling,
            ref throttleState,
            (uint)sizeof(NativeMethods.PROCESS_POWER_THROTTLING_STATE));
        if (!throttleOk)
        {
            Debug.WriteLine($"[ FAIL ] SetProcessInformation(ProcessPowerThrottling) error={Marshal.GetLastWin32Error()}");
        }
    }

    // ==================================================================
    // 転送中だけの一時解除 (TCP 50056 のファイル送受信。2026-10-31 ユーザー指示)
    // ==================================================================

    private static readonly object s_transferBoostGate = new();
    private static int s_transferBoostCount;
    // そのうち Turbo (ABOVE_NORMAL_PRIORITY_CLASS) で動いている転送の数。
    private static int s_turboCount;

    // 転送開始の直前に適用されていたアフィニティマスク (通常は E コアのマスク)。0 = 復帰不要 (取得 / 変更に失敗した)。
    private static ulong s_affinityBeforeBoost;

    /// <summary>
    /// TCP 50056 のファイル送受信の間だけ、自プロセスの EcoQoS (IDLE_PRIORITY_CLASS + EXECUTION_SPEED スロットリング) と
    /// E コアアフィニティ固定を外し、システムの全コア (P コアを含む) で動かす。ディスク読み出し / SHA-256 / ソケット書き込みが
    /// E コアで頭打ちにならないようにするため (CLAUDE.md 3 の例外、2026-10-31 ユーザー指示)。
    /// 返したスコープの Dispose で元の省電力設定と E コアアフィニティへ戻す。送信と受信が重なっても参照カウントで数え、
    /// 最初の 1 件で外し、最後の 1 件が終わった時に必ず戻す。Python プロセスには触れない。
    /// </summary>
    /// <param name="turbo">
    /// true (network.transfer_speed_mode = Turbo20M): さらにプロセスの優先度クラスを ABOVE_NORMAL に上げる
    /// (転送の非同期処理はスレッドプールで動くため、個々のスレッドの優先度ではなくプロセスの優先度クラスで上げる)。
    /// Turbo の転送が 1 件も無くなった時に NORMAL へ、全転送の終了で IDLE へ戻す。
    /// </param>
    public static TransferBoostScope BeginTransferBoost(bool turbo = false)
    {
        lock (s_transferBoostGate)
        {
            IntPtr hProcess = NativeMethods.GetCurrentProcess();
            if (s_transferBoostCount++ == 0)
            {
                SetEcoMode(hProcess, false, out _, out _);
                ReleaseAffinityForBoost(hProcess);
            }

            if (turbo && s_turboCount++ == 0 && !NativeMethods.SetPriorityClass(hProcess, NativeMethods.ABOVE_NORMAL_PRIORITY_CLASS))
            {
                Debug.WriteLine($"[ FAIL ] SetPriorityClass(ABOVE_NORMAL) error={Marshal.GetLastWin32Error()}");
            }
        }

        return new TransferBoostScope(turbo);
    }

    private static void EndTransferBoost(bool turbo)
    {
        lock (s_transferBoostGate)
        {
            IntPtr hProcess = NativeMethods.GetCurrentProcess();
            bool turboEnded = turbo && s_turboCount > 0 && --s_turboCount == 0;
            if (s_transferBoostCount > 0 && --s_transferBoostCount == 0)
            {
                RestoreAffinityAfterBoost(hProcess);
                SetEcoMode(hProcess, true, out _, out _);
            }
            else if (turboEnded && !NativeMethods.SetPriorityClass(hProcess, NativeMethods.NORMAL_PRIORITY_CLASS))
            {
                // Turbo 以外の転送がまだ続いている: ブースト中の NORMAL へ戻す。
                Debug.WriteLine($"[ FAIL ] SetPriorityClass(NORMAL) error={Marshal.GetLastWin32Error()}");
            }
        }
    }

    /// <summary>
    /// 今のアフィニティマスクを覚え、システムアフィニティマスク (全コア) を適用する。
    /// 既に全コアで動いている場合 (E コア固定が無効だった / 4 論理プロセッサ未満) は何もしない。s_transferBoostGate の内側で呼ぶ。
    /// </summary>
    private static void ReleaseAffinityForBoost(IntPtr hProcess)
    {
        s_affinityBeforeBoost = 0;
        if (!NativeMethods.GetProcessAffinityMask(hProcess, out UIntPtr processMaskPtr, out UIntPtr systemMaskPtr))
        {
            Debug.WriteLine($"[ FAIL ] GetProcessAffinityMask error={Marshal.GetLastWin32Error()}");
            return;
        }

        ulong processMask = (ulong)processMaskPtr;
        ulong systemMask = (ulong)systemMaskPtr;
        if (systemMask == 0 || processMask == systemMask)
        {
            return;
        }

        if (NativeMethods.SetProcessAffinityMask(hProcess, (IntPtr)(long)systemMask))
        {
            s_affinityBeforeBoost = processMask;
        }
        else
        {
            Debug.WriteLine($"[ FAIL ] SetProcessAffinityMask (transfer boost) error={Marshal.GetLastWin32Error()}");
        }
    }

    /// <summary>転送開始の直前のアフィニティマスク (E コア) へ戻す。s_transferBoostGate の内側で呼ぶ。</summary>
    private static void RestoreAffinityAfterBoost(IntPtr hProcess)
    {
        ulong mask = s_affinityBeforeBoost;
        s_affinityBeforeBoost = 0;
        if (mask == 0)
        {
            return;
        }

        if (!NativeMethods.SetProcessAffinityMask(hProcess, (IntPtr)(long)mask))
        {
            Debug.WriteLine($"[ FAIL ] SetProcessAffinityMask (restore) error={Marshal.GetLastWin32Error()}");
        }
    }

    /// <summary>
    /// <see cref="BeginTransferBoost"/> のスコープ。using で囲み、例外 / キャンセルの経路でも省電力設定へ戻す。
    /// 二重に Dispose しても 1 回だけ数える。
    /// </summary>
    public sealed class TransferBoostScope : IDisposable
    {
        private readonly bool _turbo;
        private int _ended;

        internal TransferBoostScope(bool turbo)
        {
            _turbo = turbo;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                EndTransferBoost(_turbo);
            }
        }
    }

    /// <summary>
    /// E コア (高効率コア) のアフィニティマスクを算出する。
    /// ハイブリッド CPU: EfficiencyClass が最小のコア群。
    /// 非ハイブリッド CPU: 仕様書 3.3 に従い論理プロセッサ後半 (4 論理プロセッサ未満は 0 = 変更なし)。
    /// 戻り値はシステムアフィニティマスクとの積を取った値で、プロセスグループ 0 のみを対象とする。
    /// </summary>
    public static ulong ComputeEfficiencyCoreMask(IntPtr hProcess, out bool hybridDetected)
    {
        hybridDetected = false;
        if (!NativeMethods.GetProcessAffinityMask(hProcess, out _, out UIntPtr systemMaskPtr))
        {
            return 0;
        }

        ulong systemMask = (ulong)systemMaskPtr;
        int systemCount = BitOperations.PopCount(systemMask);
        if (systemCount < 4)
        {
            return 0;
        }

        ulong efficiencyMask = QueryLowestEfficiencyClassMask(out hybridDetected) & systemMask;
        if (hybridDetected && efficiencyMask != 0)
        {
            return efficiencyMask;
        }

        // 仕様書 3.3: 後半の論理プロセッサを選択する。
        int startOrdinal = systemCount / 2;
        int ordinal = 0;
        ulong fallbackMask = 0;
        for (int bit = 0; bit < 64; bit++)
        {
            ulong flag = 1UL << bit;
            if ((systemMask & flag) == 0)
            {
                continue;
            }

            if (ordinal >= startOrdinal)
            {
                fallbackMask |= flag;
            }

            ordinal++;
        }

        return fallbackMask;
    }

    /// <summary>
    /// GetLogicalProcessorInformationEx(RelationProcessorCore) を解析し、
    /// EfficiencyClass が最小のコアに属する論理プロセッサのマスク (グループ 0) を返す。
    /// </summary>
    private static ulong QueryLowestEfficiencyClassMask(out bool hybridDetected)
    {
        hybridDetected = false;
        uint length = 0;
        NativeMethods.GetLogicalProcessorInformationEx(NativeMethods.RelationProcessorCore, null, ref length);
        if (length == 0)
        {
            return 0;
        }

        byte[] buffer = new byte[length];
        fixed (byte* basePtr = buffer)
        {
            if (!NativeMethods.GetLogicalProcessorInformationEx(NativeMethods.RelationProcessorCore, basePtr, ref length))
            {
                return 0;
            }

            // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX レイアウト:
            //   +0 Relationship (int), +4 Size (int)
            //   PROCESSOR_RELATIONSHIP: +8 Flags, +9 EfficiencyClass, +30 GroupCount, +32 GroupMask[0]
            //   GROUP_AFFINITY: +0 Mask (KAFFINITY), +8 Group (WORD)
            const int OffsetEfficiencyClass = 9;
            const int OffsetGroupCount = 30;
            const int OffsetGroupMask = 32;
            const int GroupAffinitySize = 16;

            byte minClass = byte.MaxValue;
            byte maxClass = byte.MinValue;
            int offset = 0;
            while (offset + OffsetGroupMask <= (int)length)
            {
                byte* entry = basePtr + offset;
                int size = *(int*)(entry + 4);
                if (size <= 0)
                {
                    break;
                }

                if (*(int*)entry == NativeMethods.RelationProcessorCore)
                {
                    byte efficiencyClass = entry[OffsetEfficiencyClass];
                    if (efficiencyClass < minClass)
                    {
                        minClass = efficiencyClass;
                    }

                    if (efficiencyClass > maxClass)
                    {
                        maxClass = efficiencyClass;
                    }
                }

                offset += size;
            }

            if (minClass == byte.MaxValue || maxClass <= minClass)
            {
                return 0;
            }

            hybridDetected = true;
            ulong mask = 0;
            offset = 0;
            while (offset + OffsetGroupMask <= (int)length)
            {
                byte* entry = basePtr + offset;
                int size = *(int*)(entry + 4);
                if (size <= 0)
                {
                    break;
                }

                if (*(int*)entry == NativeMethods.RelationProcessorCore && entry[OffsetEfficiencyClass] == minClass)
                {
                    ushort groupCount = *(ushort*)(entry + OffsetGroupCount);
                    for (int g = 0; g < groupCount; g++)
                    {
                        byte* affinity = entry + OffsetGroupMask + (g * GroupAffinitySize);
                        if (affinity + GroupAffinitySize > basePtr + length)
                        {
                            break;
                        }

                        ushort group = *(ushort*)(affinity + 8);
                        if (group == 0)
                        {
                            mask |= *(ulong*)affinity;
                        }
                    }
                }

                offset += size;
            }

            return mask;
        }
    }
}
