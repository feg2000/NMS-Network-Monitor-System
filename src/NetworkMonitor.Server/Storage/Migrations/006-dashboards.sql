-- Pages that people make in the app. They are not part of the configuration, which every server would reload for each change.
create table dashboards (
    id         uuid primary key,
    owner_id   bigint references users (id) on delete set null,
    name       text not null,
    shared     boolean not null,
    version    int not null,
    body       jsonb not null,
    updated_at timestamptz not null default now()
);
create index on dashboards (owner_id);
