# NETWORK BEAST

Local, honest network diagnostics for Windows: a live, clickable network map, a 6-phase scan, live monitoring, a low-impact Gaming Mode, and bilingual (English / Arabic RTL) UI.
No AI, no paid API, no subscription, no account, no cloud. Nothing leaves your PC.

أداة تشخيص شبكة محلية وصادقة لنظام Windows: خريطة شبكة حيّة قابلة للنقر، فحص من 6 مراحل، مراقبة حية، وضع ألعاب خفيف، وواجهة ثنائية اللغة (العربية من اليمين لليسار والإنجليزية).
بدون ذكاء اصطناعي، وبدون واجهات مدفوعة أو اشتراك أو حساب أو سحابة. لا يخرج شيء من جهازك.

---

## English

### Run
- Ready to run: download the ZIP from [Releases](https://github.com/Mwotayyem/network-beast/releases/latest), extract it, and open `NetworkBeast.exe` (64-bit Windows, no .NET install needed). It is not code-signed, so Windows SmartScreen may warn on first launch.
- From source: `dotnet run --project src\NetworkBeast.App` (needs .NET SDK 10).

### Build, test, publish
```
dotnet restore NetworkBeast.slnx
dotnet build NetworkBeast.slnx -c Release
dotnet test NetworkBeast.slnx -c Release
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
```
The publish script produces `artifacts\NetworkBeast-win-x64\` and `artifacts\NetworkBeast-<version>-win-x64.zip`. The build is **not code-signed** and there is **no installer**.

### What it does
- Reads your real adapters, addresses, gateways, DNS, DHCP and default routes from Windows on every launch and on network changes. Nothing about your PC, router, ISP or plan is hard-coded.
- **Live Network Map**: PC → adapter → gateway → internet (logical) → selected test target. Click or press Enter on any node for real details. **SCAN NETWORK** runs real probes; pulses and states come only from real probe events.
- **Smart Diagnosis**: deterministic, explainable findings with evidence, caveats and next steps; comparison with previous runs.
- **Live Monitor**: RTT, loss, RTT variation (jitter proxy) and adapter throughput charts; statistics with sample counts; manual traceroute; optional bounded speed test (your own URL) with loaded-latency check; manual import of speed-test results.
- **Gaming Center**: detects configured game processes (default `cs2`) with a read-only process list, slows sampling, pauses animations, postpones heavy tests, and records session summaries.
- **Network & Router**: adapters (MAC/own IP masked by default), active route and why it was chosen, user-supplied router/ISP/plan fields (labelled as such), opt-in read-only UPnP description, and an honest capability matrix.
- **History & Reports**: local SQLite history (minute aggregates, scans, events, sessions, speed tests, fix attempts), daily summaries, hour-of-day pattern when enough data exists, CSV/JSON export, retention and delete-all.

### New in 0.10 (V4)
- **Explain my numbers**: every number gets a verdict (Excellent → Critical, or "not enough data" / "inconclusive"), a plain explanation, what to do, and its evidence (target, time window, sample count, source). Grading follows the use profile you pick: Browsing, Video calls or Competitive gaming. Simple view is the default; Advanced shows all 8 cards.
- **Diagnose & Fix**: runs a scan, then proposes a plan in four groups. Nothing changes until you approve the plan, and Windows-level steps ask a second time. Each fix is measured before and after, and is rolled back if it did not help; history and Undo are kept. Fixes are app-local, plus `ipconfig /flushdns` only when DNS evidence exists, and `ipconfig /renew` (admin) only for an APIPA address.
- **Auto-Heal** (opt-in, off by default): repeats only app-local fixes you allow, after 3 consecutive detections, with cooldowns, daily limits, an emergency stop, and nothing disruptive during games.
- **Connected Devices** (asks first): devices from the Windows neighbor table, mDNS/SSDP announcements, reverse DNS and a bounded ping, with an optional "deeper scan" of your home subnet only. Each device shows honest presence (reachable now / seen recently / seen earlier), its sources, and a cautious "Likely …" type with the reason. MACs are masked by default. The app cannot confirm what the router considers connected.

See `FEATURE_STATUS.md` for what is Working / Partially / Unsupported in V4.

### New in 0.12
- **Repeater-aware device list**: devices behind a Wi-Fi repeater are shown separately ("via <repeater>"), instead of being merged into the repeater.
- **Wi-Fi around you** (Network & Router): a read-only scan of nearby networks, showing how crowded each channel is and which channel is best for your router. It never turns your Wi-Fi or location on.

### What it intentionally does not do
- It cannot know your real in-game ping or which game server you use, and it never claims to lower ping.
- It never logs in to, reconfigures, or reboots your router; QoS/SQM control is unavailable (no documented interface verified).
- It never changes Windows network settings, DNS servers, registry (except the opt-in "Start with Windows" entry under HKCU), firewall or adapter properties. The only Windows actions it can run are `ipconfig /flushdns`, `ipconfig /renew`, and a restart of the active physical adapter when that renewal has just failed, and only after your approval in Diagnose & Fix.
- It never blocks or kicks devices, port-scans them, or guesses passwords.
- No packet sniffing, no game hooks, no anti-cheat interaction.

See `FEATURES.md` for the full Implemented / Partial / Not supported matrix.

---

## العربية

### التشغيل
- نسخة جاهزة: حمّل ملف ZIP من [Releases](https://github.com/Mwotayyem/network-beast/releases/latest)، وفك الضغط عنه، ثم افتح `NetworkBeast.exe` (لنظام Windows 64-bit، ولا تحتاج تثبيت .NET). النسخة غير موقّعة رقمياً، فقد يظهر تحذير SmartScreen عند أول تشغيل.
- من الكود المصدري: `dotnet run --project src\NetworkBeast.App` (يتطلب .NET SDK 10).

### البناء والاختبار والنشر
```
dotnet restore NetworkBeast.slnx
dotnet build NetworkBeast.slnx -c Release
dotnet test NetworkBeast.slnx -c Release
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
```
ينتج سكربت النشر مجلداً محمولاً وملف ZIP داخل `artifacts`. النسخة **غير موقّعة رقمياً** ولا يوجد **مثبّت**.

### ماذا يفعل
- يقرأ محوّلاتك وعناوينك وبواباتك وخوادم DNS و DHCP والمسارات الافتراضية الحقيقية من Windows عند كل تشغيل وعند تغيّر الشبكة. لا شيء عن جهازك أو الراوتر أو مزوّد الخدمة أو الباقة مكتوب مسبقاً في الكود.
- **خريطة الشبكة الحيّة**: الجهاز ← المحوّل ← البوابة ← الإنترنت (منطقي) ← وجهة الفحص المختارة. انقر أو اضغط Enter على أي عقدة لرؤية التفاصيل الحقيقية. زر **فحص الشبكة** يرسل قياسات حقيقية، والنبضات والحالات ناتجة فقط عن أحداث قياس حقيقية.
- **التشخيص الذكي**: نتائج حتمية قابلة للشرح مع الأدلة والتحفظات والخطوات التالية، ومقارنة مع الفحوصات السابقة.
- **المراقبة الحية**: رسوم RTT والفقدان وتذبذب RTT وإنتاجية المحوّل؛ إحصاءات مع عدد العينات؛ تتبع مسار يدوي؛ اختبار سرعة محدود اختياري (من رابط تحدده أنت) مع فحص زمن الاستجابة تحت الحمل؛ إدخال يدوي لنتائج اختبارات السرعة.
- **مركز الألعاب**: يكتشف عمليات الألعاب المضبوطة (الافتراضي `cs2`) بقائمة عمليات للقراءة فقط، ويبطئ القياس، ويوقف الحركة، ويؤجل الاختبارات الثقيلة، ويسجل ملخص كل جلسة.
- **الشبكة والراوتر**: المحوّلات (MAC وعناوينك مخفية افتراضياً)، المسار النشط وسبب اختياره، حقول الراوتر/مزوّد الخدمة/الباقة التي تُدخلها أنت (موسومة "أدخله المستخدم")، قراءة وصف UPnP اختيارية للقراءة فقط، ومصفوفة قدرات صادقة.
- **السجل والتقارير**: سجل SQLite محلي (يشمل محاولات الإصلاح)، ملخصات يومية، نمط حسب ساعة اليوم عند توفر بيانات كافية، تصدير CSV/JSON، مدة احتفاظ وحذف كامل.

### الجديد في 0.10 (V4)
- **اشرح لي أرقامي**: كل رقم يحصل على حكم (ممتاز ← حرج، أو "بيانات غير كافية" / "غير حاسم")، وشرح بسيط، وماذا تفعل، والدليل (الوجهة، المدة، عدد العينات، المصدر). التقييم يتبع نوع الاستخدام الذي تختاره: تصفح، مكالمات فيديو، أو ألعاب تنافسية. العرض المبسّط هو الافتراضي، والمتقدم يعرض 8 بطاقات.
- **فحص وإصلاح**: يشغّل فحصاً ثم يقترح خطة من أربع مجموعات. لا يتغير شيء قبل موافقتك على الخطة، وخطوات Windows تطلب تأكيداً ثانياً. كل إصلاح يُقاس قبل وبعد، ويُتراجع عنه إن لم يُفد، مع سجل وزر تراجع. الإصلاحات داخل البرنامج فقط، إضافة إلى `ipconfig /flushdns` فقط عند وجود دليل على مشكلة DNS، و `ipconfig /renew` (بصلاحية مسؤول) فقط لعنوان APIPA.
- **الإصلاح الذاتي** (اختياري، متوقف افتراضياً): يكرر فقط الإصلاحات الداخلية التي تسمح بها، بعد 3 فحوصات متتالية، مع فترات انتظار وحدود يومية وزر إيقاف فوري، ولا شيء مزعج أثناء الألعاب.
- **الأجهزة المتصلة** (يطلب إذنك أولاً): أجهزة من جدول الجيران في Windows، وإعلانات mDNS/SSDP، و DNS العكسي، و Ping محدود، مع "فحص أعمق" اختياري لشبكتك المنزلية فقط. يعرض لكل جهاز حالة صادقة (متاح الآن / شوهد مؤخراً / شوهد سابقاً)، ومصادره، ونوعاً حذراً "على الأرجح …" مع السبب. عناوين MAC مخفية افتراضياً. البرنامج لا يستطيع تأكيد ما يعتبره الراوتر متصلاً.

راجع `FEATURE_STATUS.md` لمعرفة ما يعمل / يعمل جزئياً / غير مدعوم في V4.

### الجديد في 0.12
- **قائمة أجهزة تفهم المقوّي**: الأجهزة المتصلة عبر مقوّي الواي فاي تظهر كل واحد لوحده ("عبر <المقوّي>")، بدل أن تندمج في المقوّي نفسه.
- **الواي فاي من حولك** (صفحة الشبكة والراوتر): فحص للقراءة فقط للشبكات القريبة، يوضح ازدحام كل قناة وأفضل قناة للراوتر. لا يشغّل الواي فاي أو الموقع بنفسه أبداً.

### ما لا يفعله عمداً
- لا يعرف Ping اللعبة الحقيقي ولا خادم اللعبة، ولا يدّعي أبداً تخفيض الـPing.
- لا يسجّل الدخول إلى الراوتر ولا يغيّر إعداداته ولا يعيد تشغيله؛ التحكم بـ QoS/SQM غير متاح.
- لا يغيّر إعدادات شبكة Windows أو خوادم DNS أو السجل (باستثناء خيار "التشغيل مع Windows" الاختياري) أو الجدار الناري أو خصائص المحوّل. الإجراءات الوحيدة التي قد ينفذها في Windows هي `ipconfig /flushdns` و `ipconfig /renew` وإعادة تشغيل المحوّل الفعلي النشط إذا فشل التجديد قبلها مباشرة، وفقط بعد موافقتك في "فحص وإصلاح".
- لا يحظر الأجهزة ولا يطردها، ولا يفحص منافذها، ولا يخمّن كلمات المرور.
- لا تنصّت على الحزم، ولا تدخل في الألعاب، ولا تعامل مع أنظمة مكافحة الغش.

راجع `FEATURES.md` لمصفوفة الميزات الكاملة.
