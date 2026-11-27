# دولابي الذكي

ASP.NET Core 8 + SQL Server، ومعاه تطبيق أندرويد (WebView) في فولدر `android`.

## الرفع على MonsterASP من GitHub
1. **Websites ← موقعك ← Git deploy**
   - GitHub repository URL: لينك الريبو وآخره `.git`
   - لو الريبو Private: حط Personal access token
   - دوس **Load** واختار الـ branch (`main`)
   - Deployment type: **Build .NET app** ← **Enable Git deploy**
2. دوس **Pull latest** وبعدين **Build & publish**.
3. **مرة واحدة بس:** من **File Manager** ارفع على `wwwroot` ملف اسمه `appsettings.Production.json`
   (انسخه من `appsettings.Production.example.json` وحط فيه الـ Connection string ومفتاح Claude).
   الملف ده مش موجود في الريبو، والـ deploy مش بيلمس الملفات اللي مش في الريبو، فهيفضل زي ما هو.
4. افتح الموقع واعمل حساب. الجداول بتتعمل لوحدها في الداتا بيز.

بعد كده أي تعديل: `git push`، وبعدين **Pull latest ← Build & publish**
(أو فعّل Deploy on push لو عندك Premium).

## الـ APK
في `android/app/build.gradle` حط لينك موقعك في `SERVER_URL` واعمل Build من Android Studio،
أو حط اللينك في https://www.pwabuilder.com.

## أمان
ماتحطش الباسورد ولا مفتاح Claude في أي ملف جوه الريبو.
