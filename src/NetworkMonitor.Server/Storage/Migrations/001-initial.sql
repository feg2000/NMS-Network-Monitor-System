create table nodes (
    id          text primary key,
    url         text not null,
    version     text not null,
    config_hash text not null,
    started_at  timestamptz not null default now(),
    last_seen   timestamptz not null default now()
);

-- Each shard is a group of devices leased to one server. The epoch rises with every new owner,
-- so writes from a previous owner can be recognised and refused.
create table shards (
    id         int primary key,
    owner      text,
    epoch      bigint not null default 0,
    expires_at timestamptz not null default '-infinity'
);

create table config_items (
    kind       text not null,
    id         text not null,
    body       jsonb not null,
    updated_at timestamptz not null default now(),
    updated_by text not null,
    primary key (kind, id)
);

create table series (
    id       bigint generated always as identity primary key,
    device   text not null,
    metric   text not null,
    instance text not null,
    unique (device, metric, instance)
);

create table samples (
    series_id bigint not null,
    time      timestamptz not null,
    value     double precision not null
) partition by range (time);
create index on samples (series_id, time);

create table summaries (
    series_id bigint not null,
    time      timestamptz not null,
    min       double precision not null,
    avg       double precision not null,
    max       double precision not null,
    primary key (series_id, time)
) partition by range (time);

-- 5-minute periods that received readings and still have to be summarised.
create table summary_queue (bucket timestamptz primary key);

create table alarms (
    id              uuid primary key,
    key             text not null,
    device          text not null,
    rule            text not null,
    instance        text not null,
    severity        text not null,
    message         text not null,
    channels        text[] not null,
    raised_at       timestamptz not null,
    cleared_at      timestamptz,
    acknowledged_at timestamptz,
    acknowledged_by text,
    is_open         boolean not null
);
create index on alarms (device) where is_open;
create index on alarms (raised_at desc);

create table outbox (
    id           bigint generated always as identity primary key,
    alarm_id     uuid not null references alarms (id) on delete cascade,
    event        text not null,
    channel      text not null,
    attempts     int not null default 0,
    next_attempt timestamptz not null,
    finished_at  timestamptz,
    result       text,
    unique (alarm_id, event, channel)
);
create index on outbox (next_attempt) where finished_at is null;

create table users (
    id            bigint generated always as identity primary key,
    name          text not null unique,
    password_hash text not null,
    role          text not null,
    disabled      boolean not null default false,
    failed_logins int not null default 0,
    locked_until  timestamptz
);

create table sessions (
    token_hash bytea primary key,
    user_id    bigint not null references users (id) on delete cascade,
    expires_at timestamptz not null
);

create table audit (
    id        bigint generated always as identity primary key,
    time      timestamptz not null default now(),
    user_name text not null,
    address   text not null,
    action    text not null,
    target    text not null,
    detail    jsonb
);
create index on audit (time desc);
