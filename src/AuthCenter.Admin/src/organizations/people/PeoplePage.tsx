import { useEffect, useRef, useState } from "react";
import { PageState } from "../../components/PageState";
import { useOpenApplication } from "../applications/useApplications";
import { InvitationForm } from "../invitations/InvitationForm";
import { InvitationList } from "../invitations/InvitationList";
import { INVITATIONS_TITLE, pendingCount } from "../invitations/invitations";
import { useInvitationChanges, useInvitationList } from "../invitations/useInvitations";
import { LoadError } from "../LoadError";
import { Result } from "../Result";
import { useMembershipLoss, useOrganizationChanges } from "../useOrganization";
import { describePeopleError, roomText } from "./people";
import { PeopleList } from "./PeopleList";
import { RolesSection } from "./RolesSection";
import { usePeopleChanges, useRoleList } from "./usePeople";

/** With more people than these, the invitations are far below. */
const FEW = 10;

/** «Personas»: who is in the application, who is invited to it and the roles that it can give. */
export default function PeoplePage() {
  const { application, canManage } = useOpenApplication();
  const invitations = useInvitationList(application.id);
  const roles = useRoleList(application.id);
  const lost = useMembershipLoss(invitations.error ?? roles.error);
  const page = useOrganizationChanges(describePeopleError);
  const inviting = useInvitationChanges(page, application.id);
  const changes = usePeopleChanges(page, application.id);
  const [form, setForm] = useState<"open" | "closed" | null>(null);
  const openForm = useRef<HTMLButtonElement>(null);
  const title = useRef<HTMLHeadingElement>(null);
  useEffect(() => { if (form === "closed") openForm.current?.focus(); }, [form]);

  if (invitations.isPending || roles.isPending || lost) return <PageState title="Cargando las personas" busy />;
  if (!invitations.data || !roles.data)
    return <LoadError title="No pudimos cargar las personas" error={invitations.error ?? roles.error} onRetry={() => { void invitations.refetch(); void roles.refetch(); }} />;

  const canInvite = canManage && application.isActive;
  const nobody = !application.people && !invitations.data.length;
  const inForm = canInvite && form === "open";
  // It is what comes next. It stays open when the list stops being empty.
  if (canInvite && nobody && form === null) setForm("open");
  const pending = pendingCount(invitations.data);
  const room = roomText(application, pending);
  return (
    <>
      {page.refusal ? <Result key={page.refusal} text={page.refusal} failed /> : null}
      <section className="panel-part" aria-labelledby="people-title">
        <div className="panel-part__heading">
          <h2 className="panel-focus" id="people-title" ref={title} tabIndex={-1}>Personas</h2>
          <div className="button-group">
            {pending && application.people > FEW ? <button className="button button--secondary" type="button" onClick={() => document.getElementById(INVITATIONS_TITLE)?.focus()}>Ver las invitaciones</button> : null}
            {canInvite && !inForm ? <button className="button" type="button" ref={openForm} onClick={() => setForm("open")}>Invitar a alguien</button> : null}
          </div>
        </div>
        {room ? <p className="alert alert--warning panel-notice">{room}</p> : null}
        {inForm ? <InvitationForm changes={inviting} roles={roles.data} onSent={() => setForm("open")} {...(nobody ? {} : { onClose: () => setForm("closed") })} /> : null}
        <PeopleList application={application} roles={roles.data} changes={changes} isInviteOpen={invitations.data.some(({ state }) => state !== "Accepted")} onTurnPage={() => title.current?.focus()} />
      </section>
      <InvitationList invitations={invitations.data} changes={inviting} canSend={canInvite} />
      <RolesSection roles={roles.data} changes={changes} />
    </>
  );
}
