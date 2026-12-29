import { useInfiniteQuery } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { apiRequest, ApiError } from "../../api/client";
import type { OrganizationActivity } from "../../api/types";
import { Field } from "../../components/Field";
import { PageHeader } from "../../components/PageHeader";
import { PageState } from "../../components/PageState";
import { buildQuery } from "../../utils/format";
import { useApplicationList } from "../applications/useApplications";
import { LoadError } from "../LoadError";
import { useMembershipLoss, useOrganization } from "../useOrganization";
import { type ActivityDay, activityKey, activityUrl, byDay, describeActivityError } from "./activity";

/** «Actividad»: what the team changed and who entered the applications. */
export default function ActivityPage() {
  const applications = useApplicationList();
  const [applicationId, setApplicationId] = useState("");
  const list = applications.data?.applications ?? [];
  return (
    <>
      <PageHeader title="Actividad" description="Los cambios de tu equipo y las entradas a tus aplicaciones, lo más reciente primero." />
      {list.length ? (
        <div className="panel-activity-filter">
          <Field label="Mostrar">
            <select value={applicationId} onChange={(event) => setApplicationId(event.target.value)}>
              <option value="">Toda la empresa</option>
              {list.map(({ id, name }) => <option key={id} value={id}>{name}</option>)}
            </select>
          </Field>
        </div>
      ) : null}
      <Events key={applicationId} applicationId={applicationId} />
    </>
  );
}

function Events({ applicationId }: { applicationId: string }) {
  const { organization } = useOrganization();
  const query = useInfiniteQuery({
    queryKey: activityKey(organization.id, applicationId),
    queryFn: ({ signal, pageParam }) => apiRequest<OrganizationActivity>(`${activityUrl(organization.id)}?${buildQuery({ applicationId, before: pageParam })}`, { signal }),
    initialPageParam: "",
    getNextPageParam: ({ before }) => before,
    // It is read again whole, and there is a limit of pages by the minute.
    refetchOnWindowFocus: ({ state }) => (state.data?.pages.length ?? 0) < 2,
    gcTime: 0,
    retry: (failures, error) => failures < 1 && !(error instanceof ApiError && (error.kind !== "transient" || error.status === 429))
  });
  const lost = useMembershipLoss(query.error);
  /** The first of those that were asked for, which takes the focus: the button may be gone. */
  const [firstNew, setFirstNew] = useState<string | null>(null);

  if (query.isPending || lost) return <PageState title="Cargando la actividad" busy />;
  if (!query.data) return <LoadError title="No pudimos cargar la actividad" error={query.error} describe={describeActivityError} onRetry={() => void query.refetch()} />;

  const days = byDay(query.data.pages.flatMap(({ events }) => events));
  async function more(): Promise<void> {
    if (query.isFetchingNextPage) return;
    const { data, isFetchNextPageError } = await query.fetchNextPage();
    const added = isFetchNextPageError ? undefined : byDay(data?.pages.at(-1)?.events ?? [])[0]?.events[0];
    if (added) setFirstNew(added.event.id);
  }

  return (
    <>
      {days.map((day) => <Day key={day.title} day={day} firstNew={firstNew} />)}
      {!days.length && !query.hasNextPage ? (
        <div className="panel-empty">
          <strong>Todavía no hay actividad</strong>
          <p>{applicationId ? "Aquí verás los cambios de esta aplicación y quién entra en ella." : "Aquí verás los cambios de tu equipo y las entradas a tus aplicaciones."}</p>
        </div>
      ) : null}
      {query.isFetchNextPageError ? <p className="alert alert--error panel-notice" role="alert">{describeActivityError(query.error)}</p> : null}
      {query.hasNextPage ? <button className="button button--secondary" type="button" aria-disabled={query.isFetchingNextPage} onClick={() => void more()}>{query.isFetchingNextPage ? "Cargando…" : "Ver más"}</button> : null}
    </>
  );
}

const hour = new Intl.DateTimeFormat("es-MX", { timeStyle: "short" });

function Day({ day: { title, events }, firstNew }: { day: ActivityDay; firstNew: string | null }) {
  const added = useRef<HTMLLIElement>(null);
  useEffect(() => added.current?.focus(), [firstNew]);
  return (
    <section className="panel-part" aria-label={title}>
      <div className="panel-part__heading"><h2>{title}</h2></div>
      <ol className="panel-activity">
        {events.map(({ event: { id, at, person }, text }) => (
          <li key={id} className="panel-focus" {...(id === firstNew ? { ref: added, tabIndex: -1 } : {})}>
            <time dateTime={at}>{hour.format(new Date(at))}</time>
            <div>{text}{person?.email ? <span className="cell-detail">{person.email}</span> : null}</div>
          </li>
        ))}
      </ol>
    </section>
  );
}
