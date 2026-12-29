import { Fragment, useCallback, useEffect, useState } from "react";
import { useSearchParams } from "react-router-dom";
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

/** The page that the address asks for: the first one when it says nothing that can be one. */
const pageOf = (value: string | null) => /^[1-9]\d{0,5}$/.test(value ?? "") ? Number(value) : 1;

/** Who is in the application, a page at a time: the server looks for them. The address keeps what was looked for. */
export function PeopleList({ application, roles, changes, isInviteOpen, onTurnPage }: PeopleListProps) {
  const [address, setAddress] = useSearchParams();
  const search = address.get("buscar") ?? "";
  const page = pageOf(address.get("pagina"));
  /** Whose row went away from here last, where it was and why. */
  const [gone, setGone] = useState<{ userId: string; text: string; failed: boolean; index: number; search: string; page: number } | null>(null);
  const list = usePeopleList(application.id, search, page);
  const lost = useMembershipLoss(list.error);
  const { data } = list;
  const isOld = data !== undefined && data.search !== search;
  const lastPage = data && !list.isPlaceholderData ? Math.max(1, Math.ceil(data.total / data.pageSize)) : page;
  const goTo = useCallback((nextSearch: string, nextPage: number, replace: boolean) =>
    setAddress({ ...(nextSearch ? { buscar: nextSearch } : {}), ...(nextPage > 1 ? { pagina: String(nextPage) } : {}) }, { replace }), [setAddress]);
  // Whoever was in the last page was taken out, or the address is an old one.
  useEffect(() => { if (page > lastPage) goTo(search, lastPage, true); }, [goTo, lastPage, page, search]);

  if (lost) return null;
  const last = gone && gone.search === search && (gone.page === page || gone.page > lastPage) ? gone : null;
  const farewell = last ? <li key={`gone-${last.userId}`}><Result text={last.text} failed={last.failed} /></li> : null;
  const total = data ? count(data.total, "persona", "personas") : "";
  return (
    <>
      {application.people || search ? (
        <div className="panel-search" role="search">
          <DebouncedTextField label="Buscar por nombre o correo" value={search} onCommit={(text) => goTo(text, 1, true)} />
          <p className="panel-part__count" role="status">{isOld ? "Buscando…" : data ? search ? `${total} con «${inSentence(search)}»` : total : ""}</p>
        </div>
      ) : null}
      {data ? (
        <>
          {data.people.length || last ? (
            <ul className="panel-list" aria-label="Personas de la aplicación" aria-busy={list.isPlaceholderData}>
              {data.people.map((person, index) => (
                <Fragment key={person.userId}>
                  {last?.index === index ? farewell : null}
                  <PersonRow person={person} application={application} roles={roles} changes={changes} onStart={() => setGone(null)} onGone={(text, failed = false) => setGone({ userId: person.userId, text, failed, index, search, page })} />
                </Fragment>
              ))}
              {last && last.index >= data.people.length ? farewell : null}
            </ul>
          ) : null}
          {data.people.length || isOld || page > lastPage ? null : (
            <div className="panel-empty">
              {search ? (
                <p>No encontramos a nadie con «{inSentence(search)}». Prueba a escribirlo con sus acentos, o con otra parte del nombre o del correo.{isInviteOpen ? " Si todavía no aceptó su invitación, está más abajo." : ""}</p>
              ) : (
                <>
                  <strong>Ahora no hay nadie</strong>
                  <p>{application.entry === "Open" ? "Aquí verás a quien entre en la aplicación." : "Aquí verás a quien acepte su invitación."}</p>
                </>
              )}
            </div>
          )}
          {data.total > data.pageSize ? <Pagination page={page} pageSize={data.pageSize} totalCount={data.total} totalPages={Math.ceil(data.total / data.pageSize)} onPageChange={(next) => { goTo(search, next, false); setGone(null); onTurnPage(); }} /> : null}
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
  onGone: (text: string, failed?: boolean) => void;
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
      if (await changes.remove(person)) onGone(`${name} ya no está en «${app}».`);
    } catch (error) {
      setResult({ text: describePeopleError(error), failed: true, at: Date.now() });
    } finally {
      setQuestion(null);
    }
  }

  async function saveRoles(shown: ApplicationPerson, roleIds: string[]): Promise<boolean> {
    const now = await changes.setRoles(shown, roleIds);
    if (now === "conflict") return false;
    if (now) setResult({ text: now.roles.length ? `Los roles de ${name} ahora son: ${now.roles.map((role) => inSentence(role.name)).join(", ")}.` : `${name} ya no tiene ningún rol.`, failed: false, at: Date.now() });
    setQuestion(null);
    return true;
  }

  /** Not found by that address: they are out, or have another one. */
  function lose(): void {
    setQuestion(null);
    onGone(`No se cambió nada: ${name} ya no está en la aplicación o cambió de correo. Ya ves la lista actual.`, true);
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
        <div><dt>Tiene acceso desde</dt><dd>{formatDay(person.joinedAt)}</dd></div>
        <div><dt>Última entrada</dt><dd>{person.lastEntryAt ? formatDate(person.lastEntryAt) : "Ninguna registrada"}</dd></div>
      </dl>
      {canManage ? (
        <div className="button-group panel-row__actions">
          {roles.length ? <button className="button button--small button--secondary" type="button" onClick={() => ask("roles")}>Cambiar roles<span className="sr-only"> de {person.fullName}</span></button> : null}
          <button className="button button--small button--danger-quiet" type="button" onClick={() => ask("remove")}>Quitar<span className="sr-only"> a {person.fullName}</span></button>
        </div>
      ) : null}
      {result ? <Result key={result.at} text={result.text} failed={result.failed} /> : null}
      {question === "roles" ? <RolesDialog name={name} application={app} roles={roles} read={() => changes.read(person)} onSave={saveRoles} onLost={lose} onCancel={() => setQuestion(null)} /> : null}
      {question === "remove" || question === "removing" ? (
        <ConfirmDialog
          open busy={question === "removing"} title={`Quitar a ${name} de ${app}`} confirmLabel="Quitar" dangerous onConfirm={() => void remove()} onCancel={() => setQuestion(null)}
          detail={`${name} saldrá de ${app} en 15 minutos como mucho y no podrá volver si no le envías otra invitación. Su cuenta de AuthCenter y sus otras aplicaciones no cambian.`}
        />
      ) : null}
    </li>
  );
}
