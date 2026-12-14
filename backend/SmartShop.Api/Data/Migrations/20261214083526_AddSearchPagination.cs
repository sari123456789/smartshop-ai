using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartShop.Api.Data.Migrations
{
    /// <summary>
    /// מיגרציה תוספתית בלבד: שתי עמודות חדשות בטבלת Sessions לעימוד ("עוד").
    ///   SearchKey           - טביעת האצבע של החיפוש הנוכחי (null = אין היסטוריה, למשל סשן מ-v4).
    ///   ShownProductIdsJson - מזהי המוצרים שכבר הוצגו בחיפוש הזה; ברירת מחדל '[]' לכל השורות הקיימות.
    /// אין מחיקת נתונים ואין שינוי בעמודות קיימות, ולכן קוד v4 ממשיך לעבוד מול הסכמה החדשה (הוא פשוט מתעלם מהעמודות).
    /// Rollback של האפליקציה = החזרת התעבורה ל-revision הקודם, בלי להריץ Down (שמוחק את העמודות).
    /// </summary>
    public partial class AddSearchPagination : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SearchKey",
                table: "Sessions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ShownProductIdsJson",
                table: "Sessions",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'[]'::jsonb");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SearchKey",
                table: "Sessions");

            migrationBuilder.DropColumn(
                name: "ShownProductIdsJson",
                table: "Sessions");
        }
    }
}
