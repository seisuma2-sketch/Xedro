using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using ComTypes = System.Runtime.InteropServices.ComTypes;

namespace _1210M14R10;

/// <summary>Windows ファイアウォールの判定結果。</summary>
internal enum FirewallVerdict
{
    /// <summary>受信は許可されている (またはファイアウォールが無効)。</summary>
    Allowed,

    /// <summary>受信がブロックされている。</summary>
    Blocked,

    /// <summary>判定できなかった (ポリシーへのアクセス失敗等)。</summary>
    Unknown,
}

/// <summary>判定結果と理由 (ログ用の英語。ブロックした規則名を含む)。</summary>
internal readonly record struct FirewallCheckResult(FirewallVerdict Verdict, string Reason);

/// <summary>
/// Windows Defender ファイアウォールが、この PC の 1210M14R10 への受信 TCP (制御 50055 / データ 50056) を
/// パブリック ネットワークでブロックしているかを判定する。Wi-Fi Direct の接続は Windows では「識別されていないネットワーク」
/// (パブリック) として扱われるため、パブリック プロファイルを評価する (2026-10-27 の実機ログ: Wi-Fi Direct のリンクは確立したが、
/// 相手の TCP 50055 が 25 秒間無応答 = ファイアウォールによる破棄)。
/// 外部プロセス (netsh 等) は使わず、HNetCfg.FwPolicy2 (INetFwPolicy2) の COM を直接読む。規則の読み取りに管理者権限は不要。
/// 規則の追加 / 変更は管理者権限が必要なため行わず、利用者への案内だけを出す。
/// 判定はローカルの規則ストア (Windows セキュリティの許可一覧と同じ) を対象とし、他社製ファイアウォールは判定できない。
/// </summary>
internal static class FirewallInspector
{
    // icftypes.idl / netfw.idl の定数。
    private const int ProfilePublic = 0x4;
    private const int ProfileAll = 0x7FFFFFFF;
    private const int ProtocolTcp = 6;
    private const int ProtocolUdp = 17;
    private const int ProtocolAny = 256;
    private const int DirectionIn = 1;
    private const int DirectionOut = 2;
    private const int ActionBlock = 0;
    private const int ActionAllow = 1;
    private const int EnumOk = 0;
    private const string RuleNameP2P = "Xedro P2P";
    private const string RuleNameP2POut = "Xedro P2P Out";
    private const string RuleNameDiscovery = "Xedro Discovery";
    private const string RuleNameApp = "Xedro App";
    private const string LegacyRuleNameP2P = "1210M14R10 P2P";
    private const string LegacyRuleNameApp = "1210M14R10 App";

    /// <summary>HNetCfg.FwPolicy2 (coclass NetFwPolicy2)。</summary>
    private static readonly Guid NetFwPolicy2Clsid = new("E2B3C97F-6AE1-41AC-817A-F6F92166D7DD");
    /// <summary>HNetCfg.FWRule (coclass NetFwRule)。</summary>
    private static readonly Guid NetFwRuleClsid = new("2C5BC43E-3369-4C33-AB0C-BE9469677AF4");

    /// <summary>
    /// applicationPath のプロセスが、パブリック ネットワークで ports のすべてを TCP で受信できるかを判定する。
    /// 1 つでもブロックされていれば Blocked (理由は最初にブロックされたポート)。呼び出しは同期 (規則の列挙で数十 - 数百ミリ秒)。
    /// </summary>
    public static FirewallCheckResult CheckInboundTcp(string? applicationPath, ReadOnlySpan<int> ports)
    {
        string? application = NormalizePath(applicationPath);
        INetFwPolicy2? policy = null;
        try
        {
            Type? type = Type.GetTypeFromCLSID(NetFwPolicy2Clsid, throwOnError: false);
            if (type == null)
            {
                return new FirewallCheckResult(FirewallVerdict.Unknown, "firewall policy object is not registered");
            }

            policy = Activator.CreateInstance(type) as INetFwPolicy2;
            if (policy == null)
            {
                return new FirewallCheckResult(FirewallVerdict.Unknown, "firewall policy object is unavailable");
            }

            if (!policy.GetFirewallEnabled(ProfilePublic))
            {
                return new FirewallCheckResult(FirewallVerdict.Allowed, "firewall is off for public networks");
            }

            if (policy.GetBlockAllInboundTraffic(ProfilePublic))
            {
                return new FirewallCheckResult(FirewallVerdict.Blocked, "\"block all incoming connections\" is on for public networks");
            }

            bool defaultAllow = policy.GetDefaultInboundAction(ProfilePublic) == ActionAllow;
            var blockRules = new string?[ports.Length];
            var allowRules = new string?[ports.Length];
            ScanRules(policy, application, ports, blockRules, allowRules);

            for (int i = 0; i < ports.Length; i++)
            {
                if (blockRules[i] != null)
                {
                    return new FirewallCheckResult(FirewallVerdict.Blocked, $"TCP {ports[i]} is blocked by rule \"{blockRules[i]}\" on public networks");
                }

                if (allowRules[i] == null && !defaultAllow)
                {
                    return new FirewallCheckResult(FirewallVerdict.Blocked, $"no rule allows TCP {ports[i]} for this app on public networks");
                }
            }

            return new FirewallCheckResult(FirewallVerdict.Allowed, defaultAllow ? "default inbound action is allow" : "allowed by rule \"" + allowRules[0] + "\"");
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidCastException or InvalidComObjectException)
        {
            return new FirewallCheckResult(FirewallVerdict.Unknown, $"firewall policy query failed ({ex.GetType().Name} 0x{ex.HResult:X8})");
        }
        finally
        {
            Release(policy);
        }
    }

    /// <summary>
    /// Xedro 用の送受信許可規則 (TCP 制御/データ "Xedro P2P" / "Xedro P2P Out" + UDP 探索 "Xedro Discovery") を全プロファイル (パブリック含む) に登録する。
    /// 既存の同名規則および同一実行ファイルに対する受信規則 (Windows 確認ダイアログのキャンセルで作られた Block 規則を含む) を
    /// 先に削除してから登録する。管理者権限が必要 (COM の INetFwPolicy2 を直接操作し、netsh 等の外部プロセスは起動しない)。
    /// </summary>
    public static bool TryRegisterInboundRules(string? applicationPath, int controlPort, int dataPort, out string? error)
    {
        error = null;
        string? application = NormalizePath(applicationPath);
        if (string.IsNullOrEmpty(application) || !File.Exists(application))
        {
            error = "executable path is invalid or not found";
            return false;
        }

        INetFwPolicy2? policy = null;
        INetFwRules? rules = null;
        try
        {
            Type? policyType = Type.GetTypeFromCLSID(NetFwPolicy2Clsid, throwOnError: false);
            Type? ruleType = Type.GetTypeFromCLSID(NetFwRuleClsid, throwOnError: false);
            if (policyType == null || ruleType == null)
            {
                error = "firewall COM classes are not registered";
                return false;
            }

            policy = Activator.CreateInstance(policyType) as INetFwPolicy2;
            if (policy == null)
            {
                error = "firewall policy object is unavailable";
                return false;
            }

            rules = policy.GetRules();
            RemoveExistingInboundRules(rules, application);

            string ports = controlPort.ToString(CultureInfo.InvariantCulture) + "," + dataPort.ToString(CultureInfo.InvariantCulture);
            AddAllowRule(rules, ruleType, RuleNameP2P, application, DirectionIn, ProtocolTcp, ports);
            AddAllowRule(rules, ruleType, RuleNameP2POut, application, DirectionOut, ProtocolTcp, ports);
            // UDP 探索ポートのみを許可し、全ポート・全プロトコル開放は行わない。
            AddAllowRule(rules, ruleType, RuleNameDiscovery, application, DirectionIn, ProtocolUdp, P2PNetworkEngine.DiscoveryPort.ToString(CultureInfo.InvariantCulture));
            return true;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidCastException or InvalidComObjectException)
        {
            error = $"{ex.GetType().Name} (0x{ex.HResult:X8}): {ex.Message}";
            return false;
        }
        finally
        {
            Release(rules);
            Release(policy);
        }
    }

    private static void RemoveExistingInboundRules(INetFwRules rules, string application)
    {
        var namesToRemove = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            RuleNameP2P,
            RuleNameP2POut,
            RuleNameDiscovery,
            RuleNameApp,
            LegacyRuleNameP2P,
            LegacyRuleNameApp,
        };

        object? enumerator = null;
        try
        {
            enumerator = rules.GetNewEnum();
            if (enumerator is ComTypes.IEnumVARIANT items)
            {
                var buffer = new object?[1];
                while (items.Next(1, buffer, IntPtr.Zero) == EnumOk)
                {
                    object? item = buffer[0];
                    buffer[0] = null;
                    try
                    {
                        if (item is INetFwRule rule && rule.GetDirection() == DirectionIn)
                        {
                            string? ruleApp = rule.GetApplicationName();
                            if (!string.IsNullOrEmpty(ruleApp))
                            {
                                string? normalized = NormalizePath(Environment.ExpandEnvironmentVariables(ruleApp));
                                if (normalized != null && string.Equals(normalized, application, StringComparison.OrdinalIgnoreCase))
                                {
                                    string? name = rule.GetName();
                                    if (!string.IsNullOrEmpty(name))
                                    {
                                        namesToRemove.Add(name);
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex) when (ex is COMException or InvalidCastException)
                    {
                        // 読めない規則は無視する。
                    }
                    finally
                    {
                        Release(item);
                    }
                }
            }
        }
        finally
        {
            Release(enumerator);
        }

        foreach (string name in namesToRemove)
        {
            try
            {
                rules.Remove(name);
            }
            catch (COMException)
            {
                // 同名規則が無い / 既に削除済み。
            }
        }
    }

    private static void AddAllowRule(INetFwRules rules, Type ruleType, string name, string application, int direction, int protocol, string? localPorts)
    {
        INetFwRule? rule = null;
        try
        {
            rule = Activator.CreateInstance(ruleType) as INetFwRule
                ?? throw new InvalidCastException("firewall rule object is unavailable");
            rule.SetName(name);
            rule.SetDescription(direction == DirectionOut
                ? "Xedro P2P Wi-Fi Direct outbound allow rule"
                : "Xedro P2P Wi-Fi Direct inbound allow rule");
            rule.SetApplicationName(application);
            rule.SetDirection(direction);
            rule.SetAction(ActionAllow);
            rule.SetProfiles(ProfileAll);
            rule.SetProtocol(protocol);
            if (!string.IsNullOrEmpty(localPorts))
            {
                rule.SetLocalPorts(localPorts);
            }

            rule.SetEnabled(true);
            rules.Add(rule);
        }
        finally
        {
            Release(rule);
        }
    }

    /// <summary>受信の規則を 1 回だけ列挙し、ポートごとに該当するブロック / 許可の規則名 (最初の 1 件) を記録する。</summary>
    private static void ScanRules(INetFwPolicy2 policy, string? application, ReadOnlySpan<int> ports, string?[] blockRules, string?[] allowRules)
    {
        INetFwRules? rules = null;
        object? enumerator = null;
        try
        {
            rules = policy.GetRules();
            enumerator = rules.GetNewEnum();
            if (enumerator is not ComTypes.IEnumVARIANT items)
            {
                throw new InvalidCastException("firewall rule enumerator does not support IEnumVARIANT");
            }

            var buffer = new object?[1];
            while (items.Next(1, buffer, IntPtr.Zero) == EnumOk)
            {
                object? item = buffer[0];
                buffer[0] = null;
                try
                {
                    if (item is INetFwRule rule)
                    {
                        EvaluateRule(rule, application, ports, blockRules, allowRules);
                    }
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException)
                {
                    // 読めない規則 (破損 / 他プロセスが削除中) は判定に使わない。
                }
                finally
                {
                    Release(item);
                }
            }
        }
        finally
        {
            Release(enumerator);
            Release(rules);
        }
    }

    private static void EvaluateRule(INetFwRule rule, string? application, ReadOnlySpan<int> ports, string?[] blockRules, string?[] allowRules)
    {
        if (!rule.GetEnabled() || rule.GetDirection() != DirectionIn || (rule.GetProfiles() & ProfilePublic) == 0)
        {
            return;
        }

        int protocol = rule.GetProtocol();
        if (protocol != ProtocolTcp && protocol != ProtocolAny)
        {
            return;
        }

        int action = rule.GetAction();
        if (action != ActionAllow && action != ActionBlock)
        {
            return;
        }

        // サービス専用の規則と、ストアアプリ (AppContainer) 専用の規則はこのプロセスに当たらない。
        // AppContainer の規則 (例: "Microsoft Store") は ApplicationName が空で LocalUserOwner に所有者の SID が入る
        // (COM からは LocalAppPackageId が空で返る。この PC の実測)。デスクトップアプリの規則は LocalUserOwner が空。
        string? service = rule.GetServiceName();
        if ((!string.IsNullOrEmpty(service) && service != "*") ||
            !string.IsNullOrEmpty(rule.GetLocalAppPackageId()) ||
            !string.IsNullOrEmpty(rule.GetLocalUserOwner()))
        {
            return;
        }

        // IPsec 認証付き / ユーザーや相手の機器を限定した規則は、Wi-Fi Direct の相手 (認証なし) には当たらない。
        if (rule.GetSecureFlags() != 0 ||
            !string.IsNullOrEmpty(rule.GetLocalUserAuthorizedList()) ||
            !string.IsNullOrEmpty(rule.GetRemoteUserAuthorizedList()) ||
            !string.IsNullOrEmpty(rule.GetRemoteMachineAuthorizedList()))
        {
            return;
        }

        string? ruleApplication = rule.GetApplicationName();
        if (!string.IsNullOrEmpty(ruleApplication))
        {
            string? normalized = NormalizePath(Environment.ExpandEnvironmentVariables(ruleApplication));
            if (application == null || normalized == null || !string.Equals(normalized, application, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        // Wi-Fi Direct の仮想アダプタは無線 (Wireless) 扱い。LAN / リモート アクセス専用の規則は当たらない。
        if (!MatchesInterfaceTypes(rule.GetInterfaceTypes()))
        {
            return;
        }

        // 相手 / 自分のアドレスを限定した規則は、Wi-Fi Direct のアドレス (192.168.137.x) に当たるか判断できないため使わない
        // (LocalSubnet は Wi-Fi Direct の相手を含む)。
        if (!IsAnyAddress(rule.GetRemoteAddresses()) || !IsAnyAddress(rule.GetLocalAddresses()))
        {
            return;
        }

        string? localPorts = rule.GetLocalPorts();
        string name = rule.GetName() ?? "(unnamed)";
        string?[] target = action == ActionBlock ? blockRules : allowRules;
        for (int i = 0; i < ports.Length; i++)
        {
            if (target[i] == null && MatchesPort(localPorts, ports[i]))
            {
                target[i] = name;
            }
        }
    }

    private static bool MatchesInterfaceTypes(string? interfaceTypes)
    {
        if (string.IsNullOrWhiteSpace(interfaceTypes))
        {
            return true;
        }

        foreach (string raw in interfaceTypes.Split(','))
        {
            string type = raw.Trim();
            if (type.Equals("All", StringComparison.OrdinalIgnoreCase) || type.Equals("Wireless", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAnyAddress(string? addresses)
    {
        if (string.IsNullOrWhiteSpace(addresses))
        {
            return true;
        }

        foreach (string raw in addresses.Split(','))
        {
            string address = raw.Trim();
            if (address == "*" || address.Equals("LocalSubnet", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>LocalPorts ("*" / 空 / "80,443" / "50000-50100") が port を含むか。キーワード (RPC 等) は含まない扱い。</summary>
    private static bool MatchesPort(string? localPorts, int port)
    {
        if (string.IsNullOrWhiteSpace(localPorts))
        {
            return true;
        }

        foreach (string raw in localPorts.Split(','))
        {
            ReadOnlySpan<char> token = raw.AsSpan().Trim();
            if (token.SequenceEqual("*"))
            {
                return true;
            }

            int dash = token.IndexOf('-');
            if (dash > 0)
            {
                if (int.TryParse(token[..dash], out int low) && int.TryParse(token[(dash + 1)..], out int high) && port >= low && port <= high)
                {
                    return true;
                }
            }
            else if (int.TryParse(token, out int single) && single == port)
            {
                return true;
            }
        }

        return false;
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path.Trim().Trim('"'));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static void Release(object? comObject)
    {
        if (comObject != null && Marshal.IsComObject(comObject))
        {
            Marshal.ReleaseComObject(comObject);
        }
    }

    // ==================================================================
    // COM インターフェース (netfw.idl。vtable の順序どおりに宣言する。使うのは先頭から必要な所まで)
    // ==================================================================

    [ComImport]
    [Guid("98325047-C671-4174-8D81-DEFCD3F03186")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetFwPolicy2
    {
        int GetCurrentProfileTypes();

        [return: MarshalAs(UnmanagedType.VariantBool)]
        bool GetFirewallEnabled(int profileType);

        void SetFirewallEnabled(int profileType, [MarshalAs(UnmanagedType.VariantBool)] bool enabled);

        object GetExcludedInterfaces(int profileType);

        void SetExcludedInterfaces(int profileType, object interfaces);

        [return: MarshalAs(UnmanagedType.VariantBool)]
        bool GetBlockAllInboundTraffic(int profileType);

        void SetBlockAllInboundTraffic(int profileType, [MarshalAs(UnmanagedType.VariantBool)] bool block);

        [return: MarshalAs(UnmanagedType.VariantBool)]
        bool GetNotificationsDisabled(int profileType);

        void SetNotificationsDisabled(int profileType, [MarshalAs(UnmanagedType.VariantBool)] bool disabled);

        [return: MarshalAs(UnmanagedType.VariantBool)]
        bool GetUnicastResponsesToMulticastBroadcastDisabled(int profileType);

        void SetUnicastResponsesToMulticastBroadcastDisabled(int profileType, [MarshalAs(UnmanagedType.VariantBool)] bool disabled);

        INetFwRules GetRules();

        [return: MarshalAs(UnmanagedType.IUnknown)]
        object GetServiceRestriction();

        void EnableRuleGroup(int profileTypesBitmask, [MarshalAs(UnmanagedType.BStr)] string group, [MarshalAs(UnmanagedType.VariantBool)] bool enable);

        [return: MarshalAs(UnmanagedType.VariantBool)]
        bool IsRuleGroupEnabled(int profileTypesBitmask, [MarshalAs(UnmanagedType.BStr)] string group);

        void RestoreLocalFirewallDefaults();

        int GetDefaultInboundAction(int profileType);
    }

    [ComImport]
    [Guid("9C4C6277-5027-441E-AFAE-CA1F542DA009")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetFwRules
    {
        int GetCount();

        void Add([MarshalAs(UnmanagedType.IUnknown)] object rule);

        void Remove([MarshalAs(UnmanagedType.BStr)] string name);

        [return: MarshalAs(UnmanagedType.IUnknown)]
        object Item([MarshalAs(UnmanagedType.BStr)] string name);

        [return: MarshalAs(UnmanagedType.IUnknown)]
        object GetNewEnum();
    }

    /// <summary>INetFwRule3 (INetFwRule -> INetFwRule2 -> INetFwRule3 の全メソッドを継承順に宣言。Windows 8 以降は常に実装されている)。</summary>
    [ComImport]
    [Guid("B21563FF-D696-4222-AB46-4E89B73AB34A")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetFwRule
    {
        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetName();

        void SetName([MarshalAs(UnmanagedType.BStr)] string name);

        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetDescription();

        void SetDescription([MarshalAs(UnmanagedType.BStr)] string description);

        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetApplicationName();

        void SetApplicationName([MarshalAs(UnmanagedType.BStr)] string applicationName);

        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetServiceName();

        void SetServiceName([MarshalAs(UnmanagedType.BStr)] string serviceName);

        int GetProtocol();

        void SetProtocol(int protocol);

        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetLocalPorts();

        void SetLocalPorts([MarshalAs(UnmanagedType.BStr)] string ports);

        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetRemotePorts();

        void SetRemotePorts([MarshalAs(UnmanagedType.BStr)] string ports);

        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetLocalAddresses();

        void SetLocalAddresses([MarshalAs(UnmanagedType.BStr)] string addresses);

        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetRemoteAddresses();

        void SetRemoteAddresses([MarshalAs(UnmanagedType.BStr)] string addresses);

        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetIcmpTypesAndCodes();

        void SetIcmpTypesAndCodes([MarshalAs(UnmanagedType.BStr)] string icmpTypesAndCodes);

        int GetDirection();

        void SetDirection(int direction);

        object GetInterfaces();

        void SetInterfaces(object interfaces);

        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetInterfaceTypes();

        void SetInterfaceTypes([MarshalAs(UnmanagedType.BStr)] string interfaceTypes);

        [return: MarshalAs(UnmanagedType.VariantBool)]
        bool GetEnabled();

        void SetEnabled([MarshalAs(UnmanagedType.VariantBool)] bool enabled);

        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetGrouping();

        void SetGrouping([MarshalAs(UnmanagedType.BStr)] string grouping);

        int GetProfiles();

        void SetProfiles(int profileTypesBitmask);

        [return: MarshalAs(UnmanagedType.VariantBool)]
        bool GetEdgeTraversal();

        void SetEdgeTraversal([MarshalAs(UnmanagedType.VariantBool)] bool enabled);

        int GetAction();

        void SetAction(int action);

        // INetFwRule2
        int GetEdgeTraversalOptions();

        void SetEdgeTraversalOptions(int options);

        // INetFwRule3
        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetLocalAppPackageId();

        void SetLocalAppPackageId([MarshalAs(UnmanagedType.BStr)] string packageId);

        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetLocalUserOwner();

        void SetLocalUserOwner([MarshalAs(UnmanagedType.BStr)] string userOwner);

        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetLocalUserAuthorizedList();

        void SetLocalUserAuthorizedList([MarshalAs(UnmanagedType.BStr)] string list);

        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetRemoteUserAuthorizedList();

        void SetRemoteUserAuthorizedList([MarshalAs(UnmanagedType.BStr)] string list);

        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetRemoteMachineAuthorizedList();

        void SetRemoteMachineAuthorizedList([MarshalAs(UnmanagedType.BStr)] string list);

        int GetSecureFlags();
    }
}
