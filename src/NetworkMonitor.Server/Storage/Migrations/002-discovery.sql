-- Devices that a discovery was started from. The schedule repeats from these.
create table discovery_roots (device text primary key);
insert into discovery_roots
    select distinct body -> 'attributes' ->> 'discoveredFrom' from config_items
    where kind = 'device' and body -> 'attributes' ->> 'discoveredFrom' is not null;

-- Switches to look at again because a port came up.
create table discovery_queue (
    device   text primary key,
    due_at   timestamptz,
    last_run timestamptz,
    retries  int not null default 0
);

create table discovery_runs (
    id         bigint generated always as identity primary key,
    started_at timestamptz not null default now(),
    reason     text not null,
    root       text not null,
    found      int not null,
    added      int not null,
    message    text not null
);

-- The last scheduled time that was handled, so only one server handles each.
create table job_slots (
    name text primary key,
    slot timestamptz not null
);
