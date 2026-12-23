-- 0046: Explicit opt-in that lets Auto also change code after a ticket update (D23). Existing Auto rows keep stopping for approval.
ALTER TABLE ticket_watch ADD COLUMN auto_write INTEGER NOT NULL DEFAULT 0 CHECK(auto_write IN (0,1));
