import { Fragment, useState } from "react";
import type { ApplicationPerson, ApplicationRole, OrganizationApplication } from "../../api/types";
import { ConfirmDialog } from "../../components/ConfirmDialog";
import { DebouncedTextField } from "../../components/DebouncedTextField";
import { Pagination } from "../../components/Pagination";
import { formatDate, formatDay } from "../../utils/format";
import { LoadError } from "../LoadError";
import { inSentence } from "../organizations";
import { Result } from "../Result";
import { useMembershipLoss, useOrganization } from "../useOrganization";
import { count, describePeopleError } from "./people";
import { RolesDialog } from "./RolesDialog";
import { type PeopleChanges, usePeopleList } from "./usePeople";

interface PeopleListProps {
  application: OrganizationApplication;
  roles: ApplicationRole[];
  changes: PeopleChanges;
  /** Whether somebody who is not found may be among those who are invited. */
  isInviteOpen: boolean;
  onTurnPage: () => void;
}

/** Who is in the application, a page at a time: the server looks for them. */
export function PeopleList({ application, roles, changes, isInviteOpen, onTurnPage }: PeopleListProps) {
  const [search, setSearch] = useState("");
  const [page, setPage] = useState(1);
  /** Who was taken out last, and where they were. */
  const [gone, setGone] = useState<{ person: ApplicationPerson; index: number } | null>(null);
  const list = usePeopleList(application.id, search, page);
  const lost = useMembershipLoss(list.error);
  const { data } = list;
  // The last one of the last page was taken out.
  if (data && !list.isPlaceholderData && page > 1 && !data.people.length) setPage(Math.max(1, Math.min(page - 1, Math.ceil(data.total / data.pageSize))));

  function turnTo(next: number): void {
    setPage(next);
    setGone(null);
    onTurnPage();
  }

  if (lost) return null;
  const farewell = gone ? <li key={gone.person.userId}><Result text={`${inSentence(gone.person.fullName)} ya no está en «${inSentence(application.name)}».`} /></li> : null;
  const total = data ? count(data.total, "persona", "personas") : "";
  return (
    <>
      {application.people || search ? (
        <div className="panel-search" role="search">
          <DebouncedTextField label="Buscar por nombre o correo" value={search} onCommit={(text) => { setSearch(text); setPage(1); setGone(null); }} />
          <p className="panel-part__count" role="status">{data ? search ? `${total} con «${inSentence(search)}»` : total : ""}</p>
        </div>
      ) : null}
      {data ? (
        <>
          {data.people.length || gone ? (
            <ul className="panel-list" aria-label="Personas de la aplicación" aria-busy={list.isPlaceholderData}>
              {data.people.map((person, index) => (
                <Fragment key={person.userId}>
                  {gone?.index === index ? farewell : null}
                  <PersonRow person={person} application={application} roles={roles} changes={changes} onStart={() => setGone(null)} onGone={() => setGone({ person, index })} />
                </Fragment>
              ))}
              {gone && gone.index >= data.people.length ? farewell : null}
            </ul>
          ) : (
            <div className="panel-empty">
              {search ? (
                <p>No encontramos a nadie con «{inSentence(search)}». Prueba a escribirlo con sus acentos, o con otra parte del nombre o del correo.{isInviteOpen ? " Si todavía no aceptó su invitación, está más abajo." : ""}</p>
              ) : (
                <>
                  <strong>Todavía no ha entrado nadie</strong>
                  <p>{application.entry === "Open" ? "Aquí verás a quien entre en la aplicación." : "Aquí verás a quien acepte su invitación."}</p>
                </>
              )}
            </div>
          )}
          {data.total > data.pageSize ? <Pagination page={page} pageSize={data.pageSize} totalCount={data.total} totalPages={Math.ceil(data.total / data.pageSize)} onPageChange={turnTo} /> : null}
        </>
      ) : list.isPending ? <p className="panel-text">Cargando…</p> : <LoadError title="No pudimos cargar las personas" error={list.error} onRetry={() => void list.refetch()} />}
    </>
  );
}

interface PersonRowProps {
  person: ApplicationPerson;
  application: OrganizationApplication;
  roles: ApplicationRole[];
  changes: PeopleChanges;
  onStart: () => void;
  onGone: () => void;
}

function PersonRow({ person, application, roles, changes, onStart, onGone }: PersonRowProps) {
  const { canManage } = useOrganization();
  const [question, setQuestion] = useState<"roles" | "remove" | "removing" | null>(null);
  const [result, setResult] = useState<{ text: string; failed: boolean; at: number } | null>(null);
  const name = inSentence(person.fullName);
  const app = inSentence(application.name);

  function ask(what: "roles" | "remove"): void {
    setResult(null);
    onStart();
    setQuestion(what);
  }

  async function remove(): Promise<void> {
    setQuestion("removing");
    try {
      if (await changes.remove(person)) onGone();
    } catch (error) {
      setResult({ text: describePeopleError(error), failed: true, at: Date.now() });
    } finally {
      setQuestion(null);
    }
  }

  async function saveRoles(roleIds: string[]): Promise<void> {
    const now = await changes.setRoles(person, roleIds);
    if (now) setResult({ text: now.roles.length ? `Los roles de ${name} ahora son: ${now.roles.map((role) => inSentence(role.name)).join(", ")}.` : `${name} ya no tiene ningún rol.`, failed: false, at: Date.now() });
    setQuestion(null);
  }

  return (
    <li className="panel-row">
      <div className="panel-member__person">
        <strong><bdi>{person.fullName}</bdi></strong>
        {person.roles.map((role) => <span className="tag" key={role.id}><bdi>{role.name}</bdi></span>)}
        {roles.length && !person.roles.length ? <span className="muted panel-row__none">Sin rol</span> : null}
        <span className="cell-detail">{person.email}</span>
      </div>
      <dl className="panel-row__dates">
        <div><dt>Entró por primera vez</dt><dd>{formatDay(person.joinedAt)}</dd></div>
        <div><dt>Última entrada</dt><dd>{person.lastEntryAt ? formatDate(person.lastEntryAt) : "Ninguna registrada"}</dd></div>
      </dl>
      {canManage ? (
        <div className="button-group panel-row__actions">
          {roles.length ? <button className="button button--small button--secondary" type="button" onClick={() => ask("roles")}>Cambiar roles<span className="sr-only"> de {person.fullName}</span></button> : null}
          <button className="button button--small button--danger-quiet" type="button" onClick={() => ask("remove")}>Quitar<span className="sr-only"> a {person.fullName}</span></button>
        </div>
      ) : null}
      {result ? <Result key={result.at} text={result.text} failed={result.failed} /> : null}
      {question === "roles" ? <RolesDialog name={name} application={app} held={person.roles} roles={roles} onSave={saveRoles} onCancel={() => setQuestion(null)} /> : null}
      {question === "remove" || question === "removing" ? (
        <ConfirmDialog
          open busy={question === "removing"} title={`Quitar a ${name} de ${app}`} confirmLabel="Quitar" dangerous onConfirm={() => void remove()} onCancel={() => setQuestion(null)}
          detail={`${name} saldrá de ${app} en 15 minutos como mucho y no podrá volver si no le envías otra invitación. Su cuenta de AuthCenter y sus otras aplicaciones no cambian.`}
        />
      ) : null}
    </li>
  );
}
