namespace NetworkBeast.Core.Localization;

internal static partial class Catalog
{
    private static void AddEnums(Dictionary<string, (string En, string Ar)> d)
    {
        d["NodeState.Unknown"] = ("Unknown", "غير معروف");
        d["NodeState.NotTested"] = ("Not tested", "لم يُفحص");
        d["NodeState.Testing"] = ("Testing…", "جارٍ الفحص…");
        d["NodeState.Available"] = ("Available", "متاح");
        d["NodeState.Degraded"] = ("Degraded", "متراجع");
        d["NodeState.Inconclusive"] = ("ICMP blocked or inconclusive", "ICMP محجوب أو غير حاسم");
        d["NodeState.Unreachable"] = ("Not reachable", "غير قابل للوصول");
        d["NodeState.Disconnected"] = ("Disconnected", "غير متصل");
        d["NodeState.Skipped"] = ("Skipped", "تم التخطي");

        d["EdgeState.Idle"] = ("Idle", "خامل");
        d["EdgeState.Testing"] = ("Testing", "قيد الفحص");
        d["EdgeState.Ok"] = ("OK", "سليم");
        d["EdgeState.Degraded"] = ("Degraded", "متراجع");
        d["EdgeState.Failed"] = ("Failed", "فشل");
        d["EdgeState.Inconclusive"] = ("Inconclusive", "غير حاسم");
        d["EdgeState.Unknown"] = ("Unknown", "غير معروف");

        d["HealthVerdict.Healthy"] = ("Healthy", "سليم");
        d["HealthVerdict.Attention"] = ("Attention", "يحتاج انتباه");
        d["HealthVerdict.Inconclusive"] = ("Inconclusive", "غير حاسم");

        d["PhaseOutcome.Pending"] = ("Pending", "قيد الانتظار");
        d["PhaseOutcome.Success"] = ("OK", "ناجح");
        d["PhaseOutcome.Attention"] = ("Attention", "انتباه");
        d["PhaseOutcome.Failed"] = ("Failed", "فشل");
        d["PhaseOutcome.Inconclusive"] = ("Inconclusive", "غير حاسم");
        d["PhaseOutcome.Skipped"] = ("Skipped", "تم التخطي");
        d["PhaseOutcome.Cancelled"] = ("Cancelled", "أُلغي");

        d["FindingSeverity.Info"] = ("Info", "معلومة");
        d["FindingSeverity.Attention"] = ("Attention", "انتباه");
        d["FindingSeverity.Critical"] = ("Critical", "حرج");

        d["Provenance.Unknown"] = ("Unknown", "غير معروف");
        d["Provenance.WindowsApi"] = ("Windows API", "واجهة Windows");
        d["Provenance.Measured"] = ("Measured", "مُقاس");
        d["Provenance.DeviceReported"] = ("Reported by device (UPnP)", "أبلغ عنه الجهاز (UPnP)");
        d["Provenance.UserSupplied"] = ("User supplied", "أدخله المستخدم");
        d["Provenance.Simulated"] = ("Simulated (demo)", "محاكاة (عرض توضيحي)");

        d["AdapterMedia.Unknown"] = ("Unknown", "غير معروف");
        d["AdapterMedia.Ethernet"] = ("Ethernet (wired)", "Ethernet (سلكي)");
        d["AdapterMedia.WiFi"] = ("Wi-Fi", "Wi-Fi");
        d["AdapterMedia.Cellular"] = ("Cellular", "خلوي");
        d["AdapterMedia.Tunnel"] = ("Tunnel / VPN", "نفق / VPN");
        d["AdapterMedia.Loopback"] = ("Loopback", "حلقة داخلية");
        d["AdapterMedia.Other"] = ("Other", "أخرى");

        d["ProbeStatus.Success"] = ("Reply", "ردّ");
        d["ProbeStatus.Timeout"] = ("Timed out", "انتهت المهلة");
        d["ProbeStatus.Unreachable"] = ("Unreachable", "غير قابل للوصول");
        d["ProbeStatus.TtlExpired"] = ("TTL expired (hop)", "انتهى TTL (قفزة)");
        d["ProbeStatus.Error"] = ("Error", "خطأ");
        d["ProbeStatus.Cancelled"] = ("Cancelled", "أُلغي");

        d["ProbeMethod.Icmp"] = ("ICMP ping", "ICMP Ping");
        d["ProbeMethod.TcpConnect"] = ("TCP handshake", "مصافحة TCP");
        d["ProbeMethod.Dns"] = ("DNS lookup", "استعلام DNS");

        d["MotionMode.Full"] = ("Full motion", "حركة كاملة");
        d["MotionMode.Reduced"] = ("Reduced motion", "حركة مخففة");
        d["MotionMode.Static"] = ("Static (paused)", "ثابت (متوقف)");

        d["AppTheme.Dark"] = ("Dark", "داكن");
        d["AppTheme.Light"] = ("Light", "فاتح");
        d["AppLanguage.English"] = ("English", "English");
        d["AppLanguage.Arabic"] = ("العربية", "العربية");

        d["MotionPreference.FollowSystem"] = ("Follow Windows setting", "حسب إعداد Windows");
        d["MotionPreference.Full"] = ("Full animations", "حركة كاملة");
        d["MotionPreference.Reduced"] = ("Reduced motion", "حركة مخففة");

        d["GamingModePreference.Automatic"] = ("Automatic (detect games)", "تلقائي (اكتشاف الألعاب)");
        d["GamingModePreference.AlwaysOn"] = ("Always on", "مفعّل دائماً");
        d["GamingModePreference.Off"] = ("Off", "متوقف");

        d["ActiveSelectionReason.None"] = ("No active route", "لا يوجد مسار نشط");
        d["ActiveSelectionReason.UserPreferred"] = ("Chosen by you in Settings", "اخترته أنت في الإعدادات");
        d["ActiveSelectionReason.WindowsBestRoute"] = ("Windows best route (GetBestInterface)", "أفضل مسار حسب Windows ‏(GetBestInterface)");
        d["ActiveSelectionReason.LowestMetricDefaultRoute"] = ("Lowest-metric default route", "المسار الافتراضي ذو أقل Metric");
        d["ActiveSelectionReason.FirstUpAdapterWithGateway"] = ("First connected adapter with a gateway", "أول محوّل متصل لديه بوابة");
        d["ActiveSelectionReason.UpAdapterWithoutGateway"] = ("Connected adapter without a gateway", "محوّل متصل بدون بوابة");

        d["LatencySeriesKind.Gateway"] = ("Gateway", "البوابة");
        d["LatencySeriesKind.Target"] = ("Target", "الوجهة");

        d["SpeedTestSource.BoundedHttpDownload"] = ("Measured: bounded HTTP download", "مُقاس: تحميل HTTP محدود");
        d["SpeedTestSource.ManualImport"] = ("Manually imported", "أُدخل يدوياً");

        d["ActionRisk.None"] = ("None", "لا يوجد");
        d["ActionRisk.Low"] = ("Low", "منخفض");
        d["ActionRisk.Medium"] = ("Medium", "متوسط");
        d["ActionRisk.High"] = ("High", "مرتفع");

        d["ActionRunStatus.Applied"] = ("Applied and verified", "طُبّق وتم التحقق منه");
        d["ActionRunStatus.AlreadyInDesiredState"] = ("Already in the requested state", "في الحالة المطلوبة مسبقاً");
        d["ActionRunStatus.PrerequisiteFailed"] = ("Prerequisite not met", "شرط مسبق غير متحقق");
        d["ActionRunStatus.VerificationFailedRolledBack"] = ("Verification failed — rolled back", "فشل التحقق — تم التراجع");
        d["ActionRunStatus.VerificationFailedRollbackFailed"] = ("Verification failed — rollback failed", "فشل التحقق — وفشل التراجع");
        d["ActionRunStatus.Failed"] = ("Failed", "فشل");
        d["ActionRunStatus.RolledBack"] = ("Rolled back", "تم التراجع");
    }
}
