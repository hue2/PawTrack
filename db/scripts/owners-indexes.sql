-- Lets the Owners page read owners already in name order (all cities, or one city) and stop after one page.
CREATE INDEX IF NOT EXISTS "IX_Users_LastName_FirstName_Id" ON "Users" ("LastName", "FirstName", "Id");
CREATE INDEX IF NOT EXISTS "IX_Users_City_LastName_FirstName_Id" ON "Users" ("City", "LastName", "FirstName", "Id");
VACUUM (ANALYZE) "Users";
