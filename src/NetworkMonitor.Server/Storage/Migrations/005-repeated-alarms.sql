alter table alarms add column times int not null default 1;
alter table alarms add column first_at timestamptz;

-- An alarm that came back replaces the earlier one, which until now stayed open for ever.
update alarms a set is_open = false
where a.is_open and a.cleared_at is not null and exists (select 1 from alarms b where b.device = a.device and b.key = a.key and b.raised_at > a.raised_at);
