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
  const [form, setForm] = useState<"unopened" | "first" | "open" | "closed" | null>(null);
  const [wasActive, setWasActive] = useState(application.isActive);
  const openForm = useRef<HTMLButtonElement>(null);
  const title = useRef<HTMLHeadingElement>(null);
  const loaded = Boolean(invitations.data && roles.data);
  useEffect(() => { if (form === "closed") openForm.current?.focus(); }, [form]);
  // The link that led here may be gone with its page.
  useEffect(() => { if (loaded && document.activeElement === document.body) title.current?.focus(); }, [loaded]);
  // A refusal because it was off is not true any more.
  if (application.isActive !== wasActive) {
    setWasActive(application.isActive);
    if (application.isActive) page.clearRefusal();
  }

  if (invitations.isPending || roles.isPending || lost) return <PageState title="Cargando las personas" busy />;
  if (!invitations.data || !roles.data)
    return <LoadError title="No pudimos cargar las personas" error={invitations.error ?? roles.error} onRetry={() => { void invitations.refetch(); void roles.refetch(); }} />;

  const canInvite = canManage && application.isActive;
  const nobody = !application.people && !invitations.data.length;
  const inForm = canInvite && (form === "open" || form === "first");
  // At first, it is what comes next when there is nobody. Not once the last one is taken out.
  if (form === null) setForm(canInvite && nobody ? "first" : "unopened");
  const pending = pendingCount(invitations.data);
  const room = roomText(application, pending, canInvite);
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
        {inForm ? <InvitationForm invitations={invitations.data} changes={inviting} roles={roles.data} onSent={() => setForm("open")} {...(nobody && form === "first" ? {} : { onClose: () => setForm("closed") })} /> : null}
        <PeopleList application={application} roles={roles.data} changes={changes} isInviteOpen={invitations.data.some(({ state }) => state !== "Accepted")} onTurnPage={() => title.current?.focus()} />
      </section>
      <InvitationList invitations={invitations.data} changes={inviting} canSend={canInvite} />
      <RolesSection roles={roles.data} changes={changes} />
    </>
  );
}
