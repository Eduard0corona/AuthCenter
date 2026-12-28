import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { apiRequest } from "../api/client";
import type { Organization, OrganizationMember, OrganizationRole } from "../api/types";
import { useSession } from "../auth/session";
import { PageHeader } from "../components/PageHeader";
import { PageState } from "../components/PageState";
import { IdentityDialog } from "./IdentityDialog";
import { LoadError } from "./LoadError";
import { isNoLongerMember, isOnlyAdministrator, membersKey, organizationKey, roleLabel } from "./organizations";
import { useOrganization, useOrganizationChanges } from "./useOrganization";

/** A member and what is about to happen to them: another role, or null to remove them. */
interface PendingChange {
  member: OrganizationMember;
  role: OrganizationRole | null;
}

export function MembersPage() {
  const { user } = useSession();
  const { organization, canManage, depart } = useOrganization();
  const { attempt, refresh, refusal } = useOrganizationChanges();
  const queryClient = useQueryClient();
  const [pending, setPending] = useState<PendingChange | null>(null);
  const [feedback, setFeedback] = useState("");
  const feedbackRef = useRef<HTMLParagraphElement>(null);
  const members = useQuery({
    queryKey: membersKey(organization.id),
    queryFn: ({ signal }) => apiRequest<OrganizationMember[]>(`/api/organizations/${organization.id}/members`, { signal })
  });
  const notMember = isNoLongerMember(members.error);
  useEffect(() => { if (notMember) depart("notMember"); }, [depart, notMember]);
  // The button of the change is usually gone with it, so the focus goes to its result.
  useEffect(() => { if (feedback) feedbackRef.current?.focus(); }, [feedback]);

  if (members.isPending || notMember) return <PageState title="Cargando el equipo" busy />;
  if (!members.data) return <LoadError title="No pudimos cargar el equipo" error={members.error} onRetry={() => void members.refetch()} />;

  const team = members.data;
  const isMe = (member: OrganizationMember) => member.userId === user.id;

  async function apply({ member, role }: PendingChange, proofToken: string): Promise<void> {
    setFeedback("");
    const done = await attempt(() => apiRequest<void>(`/api/organizations/${organization.id}/members/${member.userId}`, {
      method: role ? "PUT" : "DELETE",
      headers: { "X-AuthCenter-Reauthentication": proofToken },
      ...(role ? { body: JSON.stringify({ role, version: member.version }) } : {})
    }));
    if (done && !role && isMe(member)) return depart("left");
    if (done) {
      if (role && isMe(member)) queryClient.setQueryData<Organization>(organizationKey(organization.id), (current) => current && { ...current, role });
      await refresh();
      setFeedback(resultOf({ member, role }, isMe(member), organization.name));
    }
    setPending(null);
  }

  return (
    <>
      <PageHeader title="Equipo" description={`Quiénes ven ${organization.name} y quiénes la administran.${canManage ? " Por ahora no se puede invitar a más personas desde aquí." : ""}`} />
      {refusal ? <p className="alert alert--error" role="alert">{refusal}</p> : null}
      {feedback ? <p className="alert alert--success panel-focus" role="status" ref={feedbackRef} tabIndex={-1}>{feedback}</p> : null}
      <ul className="panel-list" aria-label="Personas del equipo">
        {team.map((member) => (
          <li className="panel-member" key={member.userId}>
            <div className="panel-member__person">
              <strong>{member.fullName}</strong>{isMe(member) ? <span className="tag">Tú</span> : null}{member.canOpenPanel ? null : <span className="tag tag--inactive">{member.isActive ? "Sin acceso al panel" : "Cuenta desactivada"}</span>}
              <span className="cell-detail">{member.email}</span>
            </div>
            <span className="panel-member__role">{roleLabel(member.role)}</span>
            {canManage ? <MemberActions member={member} me={isMe(member)} only={isOnlyAdministrator(team, member)} onChoose={(role) => setPending({ member, role })} /> : null}
          </li>
        ))}
      </ul>
      {pending ? (
        <IdentityDialog
          purpose="organization.member.change" {...questionOf(pending, isMe(pending.member), organization.name)}
          onCancel={() => setPending(null)} onProof={(proofToken) => apply(pending, proofToken)}
        />
      ) : null}
    </>
  );
}

function MemberActions({ member, me, only, onChoose }: { member: OrganizationMember; me: boolean; only: boolean; onChoose: (role: OrganizationRole | null) => void }) {
  if (only) return <p className="muted panel-member__actions">Es la única persona que puede administrar la empresa.</p>;
  const whom = me ? null : <span className="sr-only"> a {member.fullName}</span>;
  const administrator = member.role === "Administrator";
  return (
    <div className="button-group panel-member__actions">
      <button className="button button--small button--secondary" type="button" onClick={() => onChoose(administrator ? "Reader" : "Administrator")}>
        {me ? "Dejar de administrar" : administrator ? "Pasar a lector" : "Hacer administrador"}{whom}
      </button>
      <button className="button button--small button--danger-quiet" type="button" onClick={() => onChoose(null)}>{me ? "Salir de la empresa" : "Quitar"}{whom}</button>
    </div>
  );
}

function questionOf({ member, role }: PendingChange, me: boolean, organization: string) {
  if (!role)
    return me
      ? { title: `Salir de ${organization}`, detail: "Perderás el acceso a la empresa en cuanto lo confirmes y no podrás volver por tu cuenta.", confirmLabel: "Salir de la empresa", dangerous: true }
      : { title: `Quitar a ${member.fullName} de ${organization}`, detail: "Dejará de ver la empresa en cuanto lo confirmes. Su cuenta de AuthCenter no se borra.", confirmLabel: "Quitar", dangerous: true };
  if (role === "Administrator")
    return { title: `Hacer administrador a ${member.fullName}`, detail: "Podrá cambiar el papel de los demás, quitarlos y cerrar la empresa.", confirmLabel: "Hacer administrador" };
  return me
    ? { title: `Dejar de administrar ${organization}`, detail: "Dejarás de poder cambiar el equipo o cerrar la empresa. Sólo otro administrador podrá devolverte ese papel.", confirmLabel: "Dejar de administrar", dangerous: true }
    : { title: `Pasar a lector a ${member.fullName}`, detail: "Seguirá viendo la empresa y su equipo, pero no podrá cambiar nada.", confirmLabel: "Pasar a lector" };
}

/** Names may end in a full stop («Acme S.A.»), so the ones that end a sentence go in quotes. */
function resultOf({ member, role }: PendingChange, me: boolean, organization: string): string {
  if (!role) return `${member.fullName} ya no pertenece a «${organization}».`;
  if (me) return `Ya no administras «${organization}». Puedes seguir viéndola.`;
  return `${member.fullName} ahora es ${roleLabel(role).toLowerCase()}.`;
}
