-- When a server was stopped on purpose. One that fails has no time to say so.
alter table nodes add column stopped_at timestamptz;
