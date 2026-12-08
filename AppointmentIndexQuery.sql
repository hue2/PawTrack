UPDATE public."Appointments" a 
SET "Status" = 'Pending'
WHERE a."Status" = 'Confirmed'
AND EXISTS (SELECT 1 FROM public."Appointments" b
                     WHERE b."VeterinarianId" = a."VeterinarianId"
                     AND b."ScheduledAt" = a."ScheduledAt"
                     AND b."Status" = 'Confirmed'
                    AND (b."RequestedAt" < a."RequestedAt"
                        OR (b."RequestedAt" = a."RequestedAt" AND b."Id" < a."Id")));

CREATE UNIQUE INDEX IF NOT EXISTS "IX_Appointments_VeterinarianId_ScheduledAt_Confirmed"
    ON public."Appointments" ("VeterinarianId", "ScheduledAt")
    WHERE "Status" = 'Confirmed';