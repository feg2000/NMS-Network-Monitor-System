-- People from the company sign-in have an external id and no password here.
alter table users alter column password_hash drop not null;
alter table users add column external_id text unique;
alter table users add column last_login timestamptz;
