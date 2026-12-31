create table events (
    id        uuid primary key,
    time      timestamptz not null,
    device    text not null,
    kind      text not null,
    source    text not null,
    instance  text not null,
    text      text not null,
    value     double precision,
    count     int not null,
    last_time timestamptz,
    detail    jsonb
);
create index on events (time desc);
create index on events (device, time desc);
create index on alarms (device, raised_at desc);
create index on alarms (cleared_at desc) where cleared_at is not null;
create index on alarms (acknowledged_at desc) where acknowledged_at is not null;
create index on audit (target, time desc);
