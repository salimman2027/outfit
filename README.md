# دولابي الذكي

ASP.NET Core 8 + SQL Server، ومعاه تطبيق أندرويد (WebView) في فولدر `android`.

## الرفع على MonsterASP من GitHub
1. **Websites ← موقعك ← Git deploy**
   - GitHub repository URL: `https://github.com/salimman2027/outfit.git`
   - دوس **Load** واختار `main`
   - Deployment type: **Build .NET app** ← **Enable Git deploy**
   - في **Protected files** اكتب: `web.config` (عشان الباسورد مايتمسحش مع كل تحديث)
2. **Pull latest** ← **Build & publish**
3. من **WebFTP** افتح `wwwroot/web.config` وعدّل سطرين بس:
   - `PUT-DB-PASSWORD` ← باسورد الداتا بيز
   - `PUT-CLAUDE-KEY` ← مفتاح Claude
4. افتح الموقع واعمل حساب. الجداول بتتعمل لوحدها.
5. (اختياري) عشان «نسيت كلمة المرور» يبعت إيميل: املا `SMTP_HOST` و`SMTP_USER` و`SMTP_PASS` في `web.config`
   (مثلاً Gmail: `smtp.gmail.com` وبورت 587 و App password من إعدادات حساب جوجل).
   لو فيه مشكلة في الداتا بيز، الموقع هيقولك السبب بالعربي.

بعد كده أي تعديل: `git push` ← **Pull latest** ← **Build & publish**.

## الـ APK
في `android/app/build.gradle` حط لينك موقعك في `SERVER_URL` واعمل Build من Android Studio،
أو حط اللينك في https://www.pwabuilder.com.

## أمان
ماتحطش الباسورد ولا مفتاح Claude في أي ملف جوه الريبو.
