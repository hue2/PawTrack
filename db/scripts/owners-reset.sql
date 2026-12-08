-- Puts the Owners query's indexes back to the state the app ships with, so every rehearsal starts from the same plan.
DROP INDEX IF EXISTS "IX_Users_LastName_FirstName_Id", "IX_Users_City_LastName_FirstName_Id";
VACUUM (ANALYZE) "Users";
SELECT (SELECT count(*) FROM "Users") AS users,
       (SELECT count(*) FROM "Pets") AS pets,
       (SELECT count(*) FROM "VetVisits") AS visits,
       (SELECT count(*) FROM pg_indexes WHERE tablename = 'Users') AS users_indexes;
