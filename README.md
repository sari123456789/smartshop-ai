# SmartShop AI — עוזר קניות חכם בעברית

עוזר קניות שיחתי לחנות אופנה. הלקוחה כותבת בעברית חופשית, למשל
"אני מחפשת נעלי ספורט לבנות במידה 38 עד 300 ש״ח", והעוזר מציג רק מוצרים שקיימים בקטלוג,
עם מחיר ומלאי אמיתיים. כשאין התאמה, הוא מציע חלופה או שואל שאלת הבהרה.

- **אפליקציה בענן:** https://smartshop-api-683791133859.me-west1.run.app
  (קטלוג המוצרים: `/catalog`)
- **טכנולוגיות:** Angular 21 · ASP.NET Core (.NET 10) · Python (FastAPI + Google ADK) · Gemini ו-Embeddings
  ב-Vertex AI · MCP · PostgreSQL · Google Cloud Run

---

## הבעיה

חיפוש לפי מילות מפתח לא מבין עברית טבעית: "משהו נוח להליכה, אבל בשחור". מנגד, צ'אטבוט LLM רגיל
עלול להמציא מוצרים, מחירים או מלאי. בחנות זו טעות שפוגעת באמון הלקוחה.

**המטרה:** שהמודל יבין את השפה וינסח את התשובה, אבל שכל עובדה (מוצר, מחיר, מידה, מלאי) תגיע
ממסד הנתונים ותאומת בצד השרת לפני שהלקוחה רואה אותה.

## ארכיטקטורה

```mermaid
flowchart LR
    U[Angular] -->|/api| API
    subgraph Cloud Run — ציבורי
        API[ASP.NET Core API<br/>+ שרת MCP + Angular]
    end
    subgraph Cloud Run — פרטי
        AG[Python FastAPI<br/>Google ADK Agent]
    end
    API -->|ID token| AG
    AG -->|Gemini| V[(Vertex AI)]
    AG -->|כלי MCP + ID token| API
    API --> DB[(PostgreSQL / Cloud SQL)]
    API -->|Embeddings| V
```

| רכיב | תפקיד |
|---|---|
| **Angular** | ממשק צ'אט בעברית (RTL), כרטיסי מוצר ועמוד קטלוג עצמאי |
| **C# (.NET 10)** | **מקור האמת:** קטלוג, מצב השיחה, כלי ה-MCP, אימות התשובה, הגבלת קצב |
| **Python (ADK)** | סוכן יחיד שמחליט אילו כלים להפעיל ומנסח את התשובה |
| **Gemini** (`gemini-3.5-flash-lite`) | הבנת שפה וניסוח בלבד. לעולם לא מקור לעובדות על מוצרים |
| **Embeddings** (`text-multilingual-embedding-002`) | דירוג סמנטי של מוצרים שכבר עברו את המסננים |
| **PostgreSQL** | קטלוג (40 מוצרים, 156 וריאנטים), סשנים, הודעות ו-Embeddings |

**כלי ה-MCP (ממומשים ב-C#):** `search_products`, `get_product_details`, `check_availability`,
`find_alternatives`. הסוכן מסיים כל תור בכלי `submit_final_answer`.

### מהלך של תור שיחה
1. Angular שולח הודעה. C# טוען את מצב השיחה ופותח **AgentRun** קצר-מועד.
2. C# קורא לשירות ה-AI הפרטי, עם Google ID token.
3. הסוכן מפעיל כלי MCP ב-C#. כל כלי מחזיר נתונים ממסד הנתונים ורושם **אסמכתה (receipt)**.
4. הסוכן מחזיר תשובה. C# מקבל רק מוצרים שמופיעים באסמכתאות של אותו תור, וקורא אותם מחדש
   ממסד הנתונים.
5. מצב השיחה נשמר רק אחרי אימות, עם בקרת מקביליות (optimistic concurrency).

---

## הרצה מקומית

### דרישות מוקדמות
Docker · .NET SDK 10.0.405 · Node.js 24 · Python 3.12

### מצב Mock (ללא חשבון Google Cloud)
מודל דטרמיניסטי ו-Embeddings מדומים. כל המערכת עובדת (קטלוג, מסננים, אימות, עמוד הקטלוג),
אבל בלי הבנת שפה אמיתית. התשובות מסומנות "מצב בדיקה".

**חלון 1 — מסד נתונים**
```powershell
git clone https://github.com/sari123456789/smartshop-ai.git
cd smartshop-ai
Copy-Item .env.example .env          # הגדירו POSTGRES_PASSWORD מקומי
docker compose up -d --wait
```

**חלון 2 — שרת C#** (http://127.0.0.1:5187)
```powershell
$env:ASPNETCORE_ENVIRONMENT = "Development"
$env:SMARTSHOP_CONNECTION_STRING = "Host=127.0.0.1;Port=5432;Database=smartshop;Username=smartshop;Password=<הסיסמה מ-.env>"
dotnet run --project backend/SmartShop.Api --no-launch-profile -- --seed              # מיגרציות + קטלוג דמו
dotnet run --project backend/SmartShop.Api --no-launch-profile -- --index-embeddings  # Embeddings מדומים
dotnet run --project backend/SmartShop.Api --no-launch-profile
```

**חלון 3 — שירות AI** (http://127.0.0.1:8081)
```powershell
cd ai-service
python -m venv .venv
.\.venv\Scripts\python -m pip install -r requirements-dev.txt
$env:AI_MODE = "mock"
.\.venv\Scripts\python -m uvicorn app.main:app --host 127.0.0.1 --port 8081
```

**חלון 4 — Angular**
```powershell
cd frontend
npm ci
npm start
```
פתחו את http://localhost:4200 (צ'אט) ואת http://localhost:4200/catalog (קטלוג).

### מצב Vertex AI (Gemini אמיתי)
דורש פרויקט GCP עם Vertex AI API מופעל, וזהות עם התפקיד `roles/aiplatform.user`.
בחלון 3, במקום `AI_MODE=mock`:
```powershell
gcloud auth application-default login
$env:AI_MODE = "vertex"
$env:GOOGLE_CLOUD_PROJECT  = "<project-id>"
$env:GOOGLE_CLOUD_LOCATION = "global"
$env:VERTEX_MODEL          = "gemini-3.5-flash-lite"
```
ל-Embeddings אמיתיים בשרת C#: `Embeddings__Mode=vertex`, `Embeddings__Project=<project-id>`.
אין מפתחות API בקבצים. האימות מתבצע דרך Application Default Credentials.

---

## בדיקות

| שירות | בדיקות | פקודה |
|---|---|---|
| C# (אינטגרציה מול PostgreSQL ב-Testcontainers) | 328 | `dotnet test tests/SmartShop.Api.IntegrationTests` |
| Python (יחידה, אינטגרציה ו-E2E) | 90 | `cd ai-service; .\.venv\Scripts\python -m pytest -q` |
| Angular (Vitest) | 55 | `cd frontend; npx ng test --watch=false` |

- **C#:** דורש Docker פעיל.
- **Python:** בדיקות האינטגרציה וה-E2E דורשות שחלונות 2 ו-3 יפעלו במצב Mock, עם מגבלת קצב מוגדלת
  לצורך בדיקות בלבד:
  `$env:RateLimiting__ChatPermitsPerMinute="1000"; $env:RateLimiting__SessionPermitsPerMinute="1000"`
- **מה נבדק:** חלק מהבדיקות משתמשות ב"מודל מתוסרט" שטועה בכוונה (מזהה מומצא, קטגוריה שגויה,
  סוג תשובה שגוי), כדי לוודא שהשרת חוסם את הטעות ולא שומר מצב שגוי.

בנוסף, בוצעו בדיקות קבלה מול Gemini אמיתי בענן, על עשרות תרחישי שיחה, לפני כל גרסה.

---

## החלטות מרכזיות

| החלטה | למה |
|---|---|
| **C# הוא מקור האמת. Gemini מבין ומנסח בלבד** | מונע המצאת מוצרים, מחירים ומלאי. כל מוצר שמוצג חייב להופיע באסמכתה של אותו תור ונבדק מחדש מול מסד הנתונים |
| **שינויי מסננים עם ציטוט ראיה** (Filter Patch) | כל שינוי מסנן חייב לצטט את הודעת הלקוחה, כך שהמודל לא יכול להמציא אילוץ או להשמיט אותו בשקט |
| **שני שירותים, ו-MCP ביניהם** | ADK זמין ב-Python, והנתונים והאבטחה נשארים ב-C#. התקשורת היא ב-ID tokens, ושירות ה-AI פרטי. הפשרה: פריסה ו-Rollback חייבים להיות מתואמים |
| **דירוג היברידי** (סמנטי 0.4, מילולי 0.6) | Embeddings בלבד דירגו גרוע בעברית. המשקל נבחר במדידת Precision/Recall על סט שאילתות מתויג (`eval/`) |
| **ראיה לכל העדפה רכה** | "נוח להליכה" מוצג כמתאים רק כשיש ציטוט מתיאור המוצר. אחרת המוצר מוצג כחלופה, עם פירוט מה אומת ומה לא |
| **ניסוח של Gemini עם שומר הודעה ו-Fallback** | תשובות טבעיות במקום תבניות. השומר בודק סתירות לעובדות (מחיר שגוי, מוצר שלא מוצג, "לא מצאתי" כשיש תוצאות). אם הוא נכשל, מוצג ניסוח דטרמיניסטי בטוח. נבחר על פני קריאת LLM נוספת, שהייתה מוסיפה זמן ועלות |
| **מצב שיחה ועימוד בצד השרת** | "תראי לי עוד" ממשיך את אותו חיפוש בלי כפילויות. מצב נשמר רק כשחיפוש באמת בוצע, ולכן שאלה כללית או בקשה לפריט שאינו בקטלוג לא משנות את המסננים |
| **ריבוי קטגוריות עם מסננים משותפים** | "חולצות, מעילים ונעליים" ו"כל המוצרים השחורים עד 200" ממומשים בהרחבה של מבנה המסננים, בלי Migration ובלי לשבור סשנים קיימים |
| **עמוד קטלוג ללא AI** | דפדוף מהיר וזול בכל המוצרים, בלי קריאה למודל |
| **אין Fallback שקט** | אם Gemini או MCP נכשלים, הלקוחה מקבלת שגיאה ברורה ולא תשובה מדומה |

תיעוד מפורט של כל שלב נמצא בתיקייה `docs/`.

---

## מה לא הספקתי ומגבלות ידועות

- **דרישות שונות לכל קטגוריה** ("נעליים לבנות עד 300 וחולצה שחורה עד 150"): המערכת לא ממזגת
  אותן אלא מסבירה ושואלת במה להתחיל. חיפושים עצמאיים במקביל לא מומשו.
- **"לבנות":** במשפט "נעלי ספורט לבנות" המילה מתפרשת כצבע לבן, בלי שאלת הבהרה. בקטלוג אין
  מוצרים לילדות.
- **השהיית Gemini:** חלק מהקריאות למודל נמשכות עשרות שניות, ונגמרות לעיתים ב-Timeout.
  מדידות הזמן מראות שהעיכוב בקריאות למודל ולא בשרת או במסד הנתונים. הסיבה עדיין לא הוכחה.
- **ריבוי קטגוריות:** המודל לא תמיד משתמש בחוזה החדש בצורה הנכונה (למשל שולח כמה שינויי
  קטגוריה נפרדים, שנדחים), וזה מוסיף סבב נוסף מול המודל.
- **שומר ההודעה הוא היוריסטי:** הוא תופס סוגי סתירות מוגדרים, אבל לא מילים נרדפות
  ("מחממים" במקום "חם").
- **כמה תכונות מאותו סוג** ("נוחות וקלות") נשמרות כערך אחד.

## מה הייתי משפרת

- **אמינות:** איחוד אוטומטי של שינויי קטגוריה כפולים, Timeout עם ניסיון חוזר, ובחינת מודל או
  אזור אחרים ב-Vertex.
- **ביצועים:** קיצור ההנחיות וההקשר שנשלחים למודל, והצגת התשובה בזרם (streaming).
- **חיפוש:** חיפושים עצמאיים לכל קטגוריה, ושאלת הבהרה במקרים דו-משמעיים.
- **תשתיות:** CI שמריץ את כל 473 הבדיקות, משימה שמנקה סשנים ישנים, וגיבויים אוטומטיים למסד הנתונים.
