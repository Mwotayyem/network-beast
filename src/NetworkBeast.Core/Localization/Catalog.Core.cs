namespace NetworkBeast.Core.Localization;

/// <summary>String table. Each entry: (English, Arabic). Placeholders use {0}, {1}… with invariant args.</summary>
internal static partial class Catalog
{
    public static readonly Dictionary<string, (string En, string Ar)> Entries = Build();

    private static Dictionary<string, (string En, string Ar)> Build()
    {
        var d = new Dictionary<string, (string En, string Ar)>(StringComparer.Ordinal);
        AddCore(d);
        AddEnums(d);
        AddUi(d);
        AddV4(d);
        // In Arabic templates, keep "{n} ms" / "{n}%" / "{n} Mbps" together as one left-to-right run.
        foreach (var key in d.Keys.ToList())
        {
            var (en, ar) = d[key];
            d[key] = (en, UnitRun().Replace(ar, m => Localizer.Lrm + m.Value + Localizer.Lrm));
        }
        return d;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\{\d+\}(?:\s?(?:ms|Mbps|MB|%))?")]
    private static partial System.Text.RegularExpressions.Regex UnitRun();

    private static void AddCore(Dictionary<string, (string En, string Ar)> d)
    {
        // Scan phases
        d["Scan.Phase.DiscoverInterfaces"] = ("Discover interfaces & route", "اكتشاف الواجهات والمسار");
        d["Scan.Phase.VerifyAdapter"] = ("Verify local adapter", "التحقق من محوّل الشبكة المحلي");
        d["Scan.Phase.CheckGateway"] = ("Check gateway", "فحص البوابة");
        d["Scan.Phase.CheckDns"] = ("Check DNS readiness", "فحص جاهزية DNS");
        d["Scan.Phase.ProbeTarget"] = ("Probe selected internet target", "قياس وجهة الإنترنت المختارة");
        d["Scan.Phase.Aggregate"] = ("Aggregate & explain results", "تجميع النتائج وشرحها");

        d["Scan.Started"] = ("Scan started — target: {0}", "بدأ الفحص — الوجهة: {0}");
        d["Scan.Discover.NoAdapter"] = ("{0} adapters found, none is connected with a usable route.", "تم العثور على {0} محوّلات، ولا يوجد أي منها متصل بمسار صالح.");
        d["Scan.Discover.Ok"] = ("{0} adapters found; active route uses \"{1}\".", "تم العثور على {0} محوّلات؛ المسار النشط يستخدم \"{1}\".");
        d["Scan.Skipped.NoAdapter"] = ("Skipped: no active network connection.", "تم التخطي: لا يوجد اتصال شبكة نشط.");
        d["Scan.Adapter.Apipa"] = ("\"{0}\" only has a self-assigned 169.254.x.x address (DHCP likely failed).", "المحوّل \"{0}\" لديه عنوان ذاتي فقط 169.254.x.x (على الأرجح فشل DHCP).");
        d["Scan.Adapter.NoAddress"] = ("\"{0}\" has no usable IP address.", "المحوّل \"{0}\" لا يملك عنوان IP صالحاً.");
        d["Scan.Adapter.Ok"] = ("\"{0}\" is up; negotiated link {1}.", "المحوّل \"{0}\" يعمل؛ سرعة الربط المتفاوض عليها {1}.");
        d["Scan.Gateway.Unknown"] = ("Skipped: Windows reports no default gateway for this interface.", "تم التخطي: لا يُبلغ Windows عن بوابة افتراضية لهذه الواجهة.");
        d["Scan.Gateway.NoIcmp"] = ("Gateway {0} did not answer {1} pings. It may block ICMP — not proof of a fault.", "البوابة {0} لم تردّ على {1} طلبات Ping. قد تحجب ICMP — وهذا ليس دليلاً على عطل.");
        d["Scan.Gateway.Loss"] = ("Gateway {0}: {1}% loss, avg {2} ms.", "البوابة {0}: فقدان {1}%، المتوسط {2} ms.");
        d["Scan.Gateway.Ok"] = ("Gateway {0} replied: avg {1} ms, p95 {2} ms.", "البوابة {0} ردّت: المتوسط {1} ms، و p95 ‏{2} ms.");
        d["Scan.Dns.Query"] = ("Resolving {0} with the Windows resolver…", "جارٍ تحليل {0} عبر محلّل Windows…");
        d["Scan.Dns.Ok"] = ("{0} resolved in {1} ms ({2} addresses).", "تم تحليل {0} خلال {1} ms ‏({2} عناوين).");
        d["Scan.Dns.Fail"] = ("Could not resolve {0}: {1}", "تعذّر تحليل {0}: {1}");
        d["Scan.Target.Unresolved"] = ("Skipped: target name {0} could not be resolved.", "تم التخطي: تعذّر تحليل اسم الوجهة {0}.");
        d["Scan.Target.TcpTry"] = ("ICMP got no reply; trying a TCP handshake on port {0}…", "لم يصل ردّ ICMP؛ جارٍ تجربة مصافحة TCP على المنفذ {0}…");
        d["Scan.Target.IcmpBlockedTcpOk"] = ("{0}: no ping replies, but a TCP handshake succeeded in {1} ms. ICMP is likely filtered.", "{0}: لا ردود Ping، لكن مصافحة TCP نجحت خلال {1} ms. على الأرجح أن ICMP محجوب.");
        d["Scan.Target.Unreachable"] = ("{0}: no ping replies and no TCP handshake.", "{0}: لا ردود Ping ولا مصافحة TCP.");
        d["Scan.Target.Ok"] = ("{0}: avg {1} ms, p95 {2} ms, RTT variation {3} ms, loss {4}%.", "{0}: المتوسط {1} ms، و p95 ‏{2} ms، وتذبذب RTT ‏{3} ms، والفقدان {4}%.");
        d["Scan.ProbeSent"] = ("Probe {1}/{2} → {0}", "قياس {1}/{2} ← {0}");
        d["Scan.Cancelled"] = ("Cancelled by user.", "أُلغي بواسطة المستخدم.");

        d["Verdict.Healthy"] = ("Healthy — {0} notes", "سليم — {0} ملاحظات");
        d["Verdict.Attention"] = ("Attention — {0} findings", "يحتاج انتباه — {0} نتائج");
        d["Verdict.Inconclusive"] = ("Inconclusive — {0} notes", "غير حاسم — {0} ملاحظات");

        // Findings
        d["F.Offline.Title"] = ("No active network connection", "لا يوجد اتصال شبكة نشط");
        d["F.Offline.Evidence"] = ("Windows reports no connected adapter with a usable address.", "لا يُبلغ Windows عن أي محوّل متصل بعنوان صالح.");
        d["F.Offline.Action"] = ("Check the cable or Wi-Fi connection, then retest.", "تحقق من الكابل أو اتصال Wi-Fi ثم أعد الفحص.");
        d["F.Apipa.Title"] = ("No valid IP address (DHCP)", "لا يوجد عنوان IP صالح (DHCP)");
        d["F.Apipa.Evidence"] = ("The adapter only has a self-assigned 169.254.x.x address.", "المحوّل يملك فقط عنواناً ذاتياً 169.254.x.x.");
        d["F.Apipa.Action"] = ("Reconnect the cable/Wi-Fi or restart the router; check that DHCP is enabled on it.", "أعد توصيل الكابل/Wi-Fi أو أعد تشغيل الراوتر؛ وتأكد أن DHCP مفعّل عليه.");
        d["F.LinkBelowPlan.Title"] = ("Link speed is below your configured plan", "سرعة الربط أقل من باقتك المُدخلة");
        d["F.LinkBelowPlan.Evidence"] = ("Adapter negotiated {0} Mbps; your plan setting is {1} Mbps.", "تفاوض المحوّل على {0} Mbps؛ وقيمة الباقة المُدخلة {1} Mbps.");
        d["F.LinkBelowPlan.Caveat"] = ("Plan speed is a value you entered; it is not detected automatically.", "سرعة الباقة قيمة أدخلتها أنت؛ ولا يتم اكتشافها تلقائياً.");
        d["F.LinkBelowPlan.Action"] = ("Check cable category/condition and the router port; Wi-Fi rates vary with signal.", "افحص فئة الكابل وحالته ومنفذ الراوتر؛ سرعات Wi-Fi تتغير مع قوة الإشارة.");
        d["F.Ethernet100.Title"] = ("Ethernet link negotiated at 100 Mbps or less", "ربط Ethernet تفاوض على 100 Mbps أو أقل");
        d["F.Ethernet100.Evidence"] = ("The driver reports {0} Mbps.", "يُبلغ التعريف عن {0} Mbps.");
        d["F.Ethernet100.Action"] = ("If you expected gigabit, try another cable or router port.", "إن كنت تتوقع جيجابت، جرّب كابلاً آخر أو منفذاً آخر في الراوتر.");
        d["F.Wifi.Title"] = ("Connected over Wi-Fi", "متصل عبر Wi-Fi");
        d["F.Wifi.Evidence"] = ("The active route uses a wireless adapter.", "المسار النشط يستخدم محوّلاً لاسلكياً.");
        d["F.Wifi.Action"] = ("For gaming, a wired connection usually gives steadier latency.", "للألعاب، الاتصال السلكي يعطي عادةً زمن استجابة أكثر ثباتاً.");
        d["F.Virtual.Title"] = ("Traffic goes through a virtual/VPN adapter", "الحركة تمر عبر محوّل افتراضي/VPN");
        d["F.Virtual.Evidence"] = ("Active adapter \"{0}\" looks virtual (name-based heuristic).", "المحوّل النشط \"{0}\" يبدو افتراضياً (استنتاج من الاسم).");
        d["F.Virtual.Caveat"] = ("Measurements reflect the tunnel path, not only your local line.", "القياسات تعكس مسار النفق وليس خطك المحلي فقط.");
        d["F.NoGateway.Title"] = ("No default gateway", "لا توجد بوابة افتراضية");
        d["F.NoGateway.Evidence"] = ("Windows has no default route for the active interface.", "لا يملك Windows مساراً افتراضياً للواجهة النشطة.");
        d["F.NoGateway.Action"] = ("Reconnect, or set a manual router address in Settings if your setup needs it.", "أعد الاتصال، أو أدخل عنوان راوتر يدوياً من الإعدادات إن احتاج إعدادك ذلك.");
        d["F.GatewayIcmpBlocked.Title"] = ("Gateway does not answer ping, but forwards traffic", "البوابة لا تردّ على Ping لكنها تمرّر الحركة");
        d["F.GatewayIcmpBlocked.Evidence"] = ("No ICMP replies from the gateway, yet the internet target was reached through it.", "لا ردود ICMP من البوابة، ومع ذلك تم الوصول إلى وجهة الإنترنت عبرها.");
        d["F.GatewayIcmpBlocked.Caveat"] = ("Many routers deprioritise or block ping; this alone is not a fault.", "كثير من الراوترات تؤخر أو تحجب Ping؛ وهذا وحده ليس عطلاً.");
        d["F.GatewaySilent.Title"] = ("Gateway and target both silent", "البوابة والوجهة لم تردّا");
        d["F.GatewaySilent.Evidence"] = ("Neither the gateway nor the internet target replied.", "لم تردّ البوابة ولا وجهة الإنترنت.");
        d["F.GatewaySilent.Action"] = ("Check the router is powered and connected; look at its WAN/internet light.", "تحقق أن الراوتر يعمل ومتصل؛ وانظر إلى ضوء WAN/الإنترنت عليه.");
        d["F.GatewayLoss.Title"] = ("Packet loss on the local link", "فقدان حزم على الربط المحلي");
        d["F.GatewayLoss.Evidence"] = ("{0}% of {1} pings to the gateway were lost.", "فُقد {0}% من {1} طلبات Ping إلى البوابة.");
        d["F.GatewayLoss.Action"] = ("Check cable/Wi-Fi signal; local loss affects everything beyond it.", "افحص الكابل/إشارة Wi-Fi؛ الفقدان المحلي يؤثر على كل ما بعده.");
        d["F.GatewayRtt.Title"] = ("High latency to the gateway", "زمن استجابة مرتفع إلى البوابة");
        d["F.GatewayRtt.Evidence"] = ("Typical response {0} ms over {1} replies (p95 {2} ms) — slow for a local link.", "الاستجابة النموذجية {0} ms عبر {1} ردود (p95 ‏{2} ms) — بطيئة لربط محلي.");
        d["F.GatewayRtt.Caveat"] = ("Routers answer ping at low priority, so this can be partly the router itself.", "الراوترات تردّ على Ping بأولوية منخفضة، لذا قد يكون جزء من ذلك من الراوتر نفسه.");
        d["F.GatewayRtt.Action"] = ("Retest while the network is idle; heavy local uploads/downloads raise this.", "أعد الفحص والشبكة خاملة؛ التحميل/الرفع الكثيف محلياً يرفع هذه القيمة.");
        d["F.DnsFail.Title"] = ("DNS resolution failed", "فشل تحليل DNS");
        d["F.DnsFail.Evidence"] = ("The Windows resolver could not resolve {0}.", "لم يتمكن محلّل Windows من تحليل {0}.");
        d["F.DnsFail.Caveat"] = ("If ping by IP works, the internet path may be fine and only name resolution is failing.", "إذا نجح Ping بالعنوان الرقمي، فقد يكون مسار الإنترنت سليماً والمشكلة فقط في تحليل الأسماء.");
        d["F.DnsFail.Action"] = ("Retest; if it persists, check the DNS servers shown in the Network Profile.", "أعد الفحص؛ وإن استمر، راجع خوادم DNS الظاهرة في ملف الشبكة.");
        d["F.DnsSlow.Title"] = ("Slow DNS response", "استجابة DNS بطيئة");
        d["F.DnsSlow.Evidence"] = ("Resolution took {0} ms.", "استغرق التحليل {0} ms.");
        d["F.DnsSlow.Caveat"] = ("DNS speed affects connecting to sites, not in-game latency once connected.", "سرعة DNS تؤثر على بدء الاتصال بالمواقع، وليس على زمن الاستجابة داخل اللعبة بعد الاتصال.");
        d["F.TargetIcmpBlocked.Title"] = ("Target filters ping; TCP works", "الوجهة تحجب Ping؛ و TCP يعمل");
        d["F.TargetIcmpBlocked.Evidence"] = ("No ICMP replies; a TCP handshake completed in {0} ms.", "لا ردود ICMP؛ واكتملت مصافحة TCP خلال {0} ms.");
        d["F.TargetIcmpBlocked.Caveat"] = ("Loss and RTT variation cannot be judged without ping replies.", "لا يمكن الحكم على الفقدان وتذبذب RTT دون ردود Ping.");
        d["F.TargetUnreachable.Title"] = ("Internet target not reachable", "وجهة الإنترنت غير قابلة للوصول");
        d["F.TargetUnreachable.Evidence"] = ("No ping replies and no TCP handshake to the selected target.", "لا ردود Ping ولا مصافحة TCP مع الوجهة المختارة.");
        d["F.TargetUnreachable.Caveat"] = ("One unreachable target does not prove the whole internet is down — try another target.", "عدم الوصول إلى وجهة واحدة لا يثبت انقطاع الإنترنت بالكامل — جرّب وجهة أخرى.");
        d["F.TargetUnreachable.Action"] = ("Select a different target and retest; check the router's internet status.", "اختر وجهة أخرى وأعد الفحص؛ وتحقق من حالة الإنترنت في الراوتر.");
        d["F.TargetLoss.Title"] = ("Packet loss to the internet target", "فقدان حزم إلى وجهة الإنترنت");
        d["F.TargetLoss.Evidence"] = ("{0}% of {1} pings were lost.", "فُقد {0}% من {1} طلبات Ping.");
        d["F.TargetLoss.Caveat"] = ("Some servers rate-limit ping; compare with the gateway and another target.", "بعض الخوادم تحدّ من Ping؛ قارن مع البوابة ومع وجهة أخرى.");
        d["F.TargetLoss.Action"] = ("If the gateway shows no loss, the loss is likely beyond your router (ISP/route).", "إذا لم يظهر فقدان عند البوابة، فالفقدان غالباً بعد الراوتر (مزوّد الخدمة/المسار).");
        d["F.TargetRtt.Title"] = ("High latency to the internet target", "زمن استجابة مرتفع إلى وجهة الإنترنت");
        d["F.TargetRtt.Evidence"] = ("Typical RTT {0} ms over {1} replies (p95 {2} ms) for the selected use.", "زمن RTT النموذجي {0} ms عبر {1} ردود (p95 ‏{2} ms) للاستخدام المختار.");
        d["F.TargetRtt.Caveat"] = ("This is RTT to the test target — not your in-game ping to a game server.", "هذا زمن RTT إلى وجهة الفحص — وليس Ping اللعبة إلى خادمها.");
        d["F.TargetRtt.Action"] = ("Check whether others are using the connection; compare at a quieter time.", "تحقق إن كان آخرون يستخدمون الاتصال؛ وقارن في وقت أهدأ.");
        d["F.Jitter.Title"] = ("High RTT variation (jitter proxy)", "تذبذب مرتفع في RTT (مؤشر Jitter)");
        d["F.Jitter.Evidence"] = ("Mean change between consecutive RTTs is {0} ms over {1} replies.", "متوسط التغير بين قياسات RTT المتتالية {0} ms عبر {1} ردود.");
        d["F.Jitter.Caveat"] = ("A simple proxy, not standardised RTP jitter.", "مؤشر مبسّط، وليس Jitter القياسي الخاص بـ RTP.");
        d["F.Jitter.Action"] = ("Variation often grows when uploads/downloads saturate the line; try the loaded-latency test.", "يزداد التذبذب غالباً عند تشبع الخط بالتحميل/الرفع؛ جرّب اختبار زمن الاستجابة تحت الحمل.");
        d["F.RouteChanged.Title"] = ("Route changed during the scan", "تغيّر المسار أثناء الفحص");
        d["F.RouteChanged.Evidence"] = ("The active adapter or gateway was different at the end of the scan.", "المحوّل النشط أو البوابة كان مختلفاً عند نهاية الفحص.");
        d["F.RouteChanged.Action"] = ("Results may mix two connections — run the scan again.", "قد تخلط النتائج بين اتصالين — أعد الفحص.");
        d["F.Bufferbloat.Title"] = ("Latency increased under load", "زاد زمن الاستجابة تحت الحمل");
        d["F.Bufferbloat.Evidence"] = ("Median RTT went from {0} ms idle to {1} ms during the bounded download.", "ارتفع وسيط RTT من {0} ms في الخمول إلى {1} ms أثناء التحميل المحدود.");
        d["F.Bufferbloat.Caveat"] = ("Queueing (bufferbloat) is possible; one test does not prove it.", "قد يكون هناك تكدّس في الطوابير (Bufferbloat)؛ واختبار واحد لا يثبت ذلك.");
        d["F.Bufferbloat.Action"] = ("Avoid big downloads/uploads while gaming; if your router has documented SQM/QoS, it may help.", "تجنب التحميل/الرفع الكبير أثناء اللعب؛ وإن كان لراوترك SQM/QoS موثّق فقد يساعد.");

        // Timeline events
        d["Ev.Resumed"] = ("PC resumed from sleep — counters rebased.", "استيقظ الجهاز من السكون — أُعيد ضبط العدادات.");
        d["Ev.NetworkLost"] = ("Connection lost on \"{0}\".", "انقطع الاتصال على \"{0}\".");
        d["Ev.NetworkRestored"] = ("Connection available on \"{0}\".", "الاتصال متاح على \"{0}\".");
        d["Ev.AdapterChanged"] = ("Active adapter changed: \"{0}\" → \"{1}\".", "تغيّر المحوّل النشط: \"{0}\" ← \"{1}\".");
        d["Ev.LinkSpeedChanged"] = ("\"{0}\" link speed changed: {1} → {2}.", "تغيّرت سرعة ربط \"{0}\": {1} ← {2}.");
        d["Ev.GatewayChanged"] = ("Default gateway changed: {0} → {1}.", "تغيّرت البوابة الافتراضية: {0} ← {1}.");
        d["Ev.AlertLoss"] = ("Packet loss {0}% to {1} (last 30 probes).", "فقدان حزم {0}% إلى {1} (آخر 30 قياساً).");
        d["Ev.AlertLatency"] = ("Typical latency {0} ms to {1} is poor for your profile (last 30 probes).", "زمن الاستجابة النموذجي {0} ms إلى {1} ضعيف لاستخدامك (آخر 30 قياساً).");
        d["Ev.GameStarted"] = ("Game detected: {0} — Gaming Mode on.", "تم اكتشاف لعبة: {0} — وضع الألعاب مفعّل.");
        d["Ev.GameEnded"] = ("Game closed: {0} — normal mode resumed.", "أُغلقت اللعبة: {0} — عاد الوضع العادي.");
        d["Ev.CpuBackoffOn"] = ("App CPU averaged {0}% — sampling slowed down to protect performance.", "متوسط استهلاك البرنامج للمعالج {0}% — تم إبطاء القياس لحماية الأداء.");
        d["Ev.ScanCompleted"] = ("Scan finished: {0}.", "انتهى الفحص: {0}.");
        d["Ev.SpeedTest"] = ("Speed test recorded: {0}.", "تم تسجيل اختبار سرعة: {0}.");

        // Map nodes
        d["Map.Node.Computer"] = ("This PC", "هذا الجهاز");
        d["Map.Node.Adapter"] = ("Network adapter", "محوّل الشبكة");
        d["Map.Node.Gateway"] = ("Router / Gateway", "الراوتر / البوابة");
        d["Map.Node.Internet"] = ("Internet (logical)", "الإنترنت (منطقي)");
        d["Map.Node.Target"] = ("Test target", "وجهة الفحص");
        d["Map.Node.Hop"] = ("Route hop", "قفزة مسار");

        // Actions
        d["Act.Startup.Title"] = ("Start NETWORK BEAST with Windows", "تشغيل NETWORK BEAST مع بدء Windows");
        d["Act.Startup.Mods"] = ("Adds/removes value \"NetworkBeast\" under HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run pointing to: {0}", "يضيف/يحذف القيمة \"NetworkBeast\" ضمن HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run وتشير إلى: {0}");
        d["Act.Startup.Impact"] = ("Convenience only — no network performance change.", "للراحة فقط — لا يغيّر أداء الشبكة.");
        d["Act.Prereq.ExeMissing"] = ("Executable path could not be determined.", "تعذّر تحديد مسار البرنامج.");
    }
}
