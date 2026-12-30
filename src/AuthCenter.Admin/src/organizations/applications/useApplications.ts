import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { useOutletContext } from "react-router-dom";
import { apiRequest, ApiError, isSigningIn } from "../../api/client";
import type { ApplicationRole, OrganizationApplication, OrganizationApplicationList } from "../../api/types";
import { organizationKey } from "../organizations";
import { useSession } from "../../auth/session";
import { type OrganizationContext, useOrganization, useOrganizationChanges } from "../useOrganization";
import { applicationKey, applicationsKey, applicationsUrl, describeApplicationError, isStored, rolesKey } from "./applications";

/** What the pages of an application get, besides what those of its organization do. */
export interface ApplicationContext extends OrganizationContext {
  application: OrganizationApplication;
  /** Whether something that is written in the page is not saved, and how its form tells it. */
  unsaved: boolean;
  onUnsaved: (unsaved: boolean) => void;
  /** That the page has just turned it off, for the notice above it to take the focus. */
  onTurnedOff: () => void;
}

/** The application of the page, from the shell around it. */
export function useOpenApplication(): ApplicationContext {
  return useOutletContext<ApplicationContext>();
}

export function useApplicationList() {
  const { organization, canManage } = useOrganization();
  const queryClient = useQueryClient();
  return useQuery({
    queryKey: applicationsKey(organization.id),
    queryFn: async ({ signal }) => {
      const list = await apiRequest<OrganizationApplicationList>(applicationsUrl(organization.id), { signal });
      // Also false for whoever stopped administering, or once it is suspended: that is read before blaming the limit.
      if (canManage && !list.canCreate) await queryClient.invalidateQueries({ queryKey: organizationKey(organization.id), exact: true });
      return list;
    }
  });
}

/** Whether the person has left the part of the page that asks, for what goes on after an answer. */
export function useGone() {
  const gone = useRef(false);
  useEffect(() => {
    gone.current = false;
    return () => { gone.current = true; };
  }, []);
  return gone;
}

/** A change of what somebody wrote, which a conflict may not be about. */
interface Saving {
  /** Whether it was made: a save whose answer was lost is later in conflict with itself. */
  isMade: (latest: OrganizationApplication) => boolean;
  /** The request over what there is now, when nobody else changed the same; otherwise null. */
  again: (latest: OrganizationApplication) => RequestInit | null;
}

/** Whoever changes the same application at the same time does not do it so many times. */
const MAX_TRIES = 3;

/** Changes to one application. See useOrganizationChanges. */
export function useApplicationChanges(applicationId: string, describe = describeApplicationError) {
  const { organization } = useOrganization();
  const { attempt, refusal, clearRefusal } = useOrganizationChanges(describe);
  const queryClient = useQueryClient();
  const key = applicationKey(organization.id, applicationId);
  const url = `${applicationsUrl(organization.id)}/${applicationId}`;

  /** The application as the change left it, with its new versions; null when it was refused. */
  async function change(action: SavedPart | "/activate" | "/deactivate" | "/promote", request: RequestInit, saving?: Saving, tries = 1): Promise<OrganizationApplication | null> {
    let changed = null as OrganizationApplication | null;
    let conflict = false;
    await attempt(async () => {
      changed = await apiRequest<OrganizationApplication>(url + action, request).catch((error: unknown) => {
        conflict = error instanceof ApiError && error.code === "CONCURRENCY_CONFLICT";
        throw error;
      });
      // A reading that began before would bring the previous one back.
      await queryClient.cancelQueries({ queryKey: key, exact: true });
      queryClient.setQueryData(key, changed);
      if (action === "/access") {
        // Whoever invites somebody right after has to see the role that they will get.
        const { defaultRoleId } = changed.access;
        const roles = rolesKey(organization.id, applicationId);
        await queryClient.cancelQueries({ queryKey: roles });
        queryClient.setQueryData<ApplicationRole[]>(roles, (list) => list?.map((role) => ({ ...role, isDefault: role.id === defaultRoleId })));
        void queryClient.invalidateQueries({ queryKey: roles });
      }
      void queryClient.invalidateQueries({ queryKey: applicationsKey(organization.id), exact: true });
    });
    const latest = queryClient.getQueryData<OrganizationApplication>(key);
    if (!conflict || !saving || !latest) return changed;
    const made = saving.isMade(latest);
    const next = made || tries === MAX_TRIES ? null : saving.again(latest);
    if (!made && !next) return null;
    clearRefusal();
    return next ? change(action, next, saving, tries + 1) : latest;
  }

  /** The new secret, shown only here; null when it was refused. */
  async function rotateSecret(proofToken: string): Promise<string | null> {
    let secret = null as string | null;
    await attempt(async () => {
      const answer = await apiRequest<{ clientSecret: string }>(`${url}/rotate-secret`, { method: "POST", headers: { "X-AuthCenter-Reauthentication": proofToken } });
      secret = answer.clientSecret;
      // It advanced the version of the connection.
      void queryClient.invalidateQueries({ queryKey: key });
    });
    return secret;
  }

  return {
    change, rotateSecret, refusal, clearRefusal,
    /** The application as it was last read, which the page may not show yet. */
    latest: () => queryClient.getQueryData<OrganizationApplication>(key),
    reread: () => queryClient.invalidateQueries({ queryKey: key })
  };
}

const same = (one: unknown, other: unknown) => JSON.stringify(one) === JSON.stringify(other);

/** What a form saves whole. */
type SavedPart = "/connection" | "/access" | "/appearance";

/** A part of the application that a form changes. */
export interface ApplicationPart<T> {
  action: SavedPart;
  /** What the server has of it, with the names that are sent. */
  stored: (application: OrganizationApplication) => object;
  /** The version that a change of it asks for. Others move it too: a new name, that of the connection. */
  version: (application: OrganizationApplication) => number;
  /** As it is written, from what is stored. */
  read: (application: OrganizationApplication) => T;
  /** What is sent of what is written, as the server stores it. */
  request: (values: T) => object;
}

/** What is being written, over what there was when it began. */
interface Draft<T> {
  base: T;
  values: T;
  inTesting: boolean;
  isActive: boolean;
  /** Whether it comes from before the session ended, for whoever finds it written. */
  isKept?: boolean;
}

const KEPT = "authcenter.unsaved";

/** What was being written in this tab when the session ended, if it is of the same person and form. */
function readKept<T>(owner: string): Draft<T> | null {
  try {
    const kept = JSON.parse(sessionStorage.getItem(KEPT) ?? "null") as { owner: string; draft: Draft<T> } | null;
    return kept?.owner === owner ? { ...kept.draft, isKept: true } : null;
  } catch { return null; /* Storage may be disabled. */ }
}

function forgetKept(): void {
  try { sessionStorage.removeItem(KEPT); } catch { /* Nothing was kept. */ }
}

/** What an application became while somebody was writing, and changes what saving it does. */
function stateNotice(before: Draft<unknown>, now: OrganizationApplication): string | null {
  if (before.inTesting && !now.inTesting) return "Mientras escribías, la aplicación pasó a producción: ya no hay límite de personas ni aviso de que es una prueba, y su gente usará lo que guardes aquí. Revisa lo que cambiaste antes de guardarlo.";
  if (before.isActive !== now.isActive) return `Mientras escribías, alguien ${now.isActive ? "reactivó la aplicación: lo que guardes vale desde ese momento" : "desactivó la aplicación: nadie puede entrar en ella hasta que la reactives"}.`;
  return null;
}

/**
 * What a form is changing of the application. What is being written is not lost when the application
 * is read again, but it is not saved over what somebody else changed there either. Both are compared
 * by what would be sent: spaces and blank lines are not a change.
 */
export function useApplicationForm<T extends object>({ action, stored, version, read, request }: ApplicationPart<T>) {
  const { application, onUnsaved } = useOpenApplication();
  const { user } = useSession();
  const { change, refusal, clearRefusal, reread } = useApplicationChanges(application.id);
  const current = read(application);
  const owner = `${user.id}${application.id}${action}`;
  const [draft, setDraft] = useState(() => readKept<T>(owner));
  const [sending, setSending] = useState(false);
  const [saved, setSaved] = useState(false);
  const [savedInProduction, setSavedInProduction] = useState(false);
  const [failure, setFailure] = useState("");
  // Once, and never for anybody else.
  useEffect(forgetKept, []);
  const moved = draft !== null && !isStored(stored(application), request(draft.base));
  // Nothing is being changed: it is as it was, or was until it changed elsewhere.
  if (draft && (same(draft.values, current) || (moved && same(request(draft.values), request(draft.base))))) setDraft(null);
  // A save without an answer had arrived. It stays as it is written, over what is stored now: the person may be in the middle of a line.
  else if (moved && isStored(stored(application), request(draft.values))) setDraft({ ...draft, base: current });

  const values = draft?.values ?? current;
  const unsaved = draft !== null && !isStored(stored(application), request(values));
  // In the same step as the change: whoever leaves right after it is asked too.
  useLayoutEffect(() => {
    onUnsaved(unsaved);
    return () => onUnsaved(false);
  }, [onUnsaved, unsaved]);
  useEffect(() => {
    if (!unsaved) return;
    function keep(): void {
      // Nobody asks before the sign-in: it is all that can be done with an expired session.
      if (isSigningIn()) try { sessionStorage.setItem(KEPT, JSON.stringify({ owner, draft })); } catch { /* It is lost, as without this. */ }
    }
    window.addEventListener("pagehide", keep);
    return () => window.removeEventListener("pagehide", keep);
  }, [draft, owner, unsaved]);

  function edit(changes: Partial<T>): void {
    setDraft({ inTesting: application.inTesting, isActive: application.isActive, base: current, ...draft, values: { ...values, ...changes } });
    setSaved(false);
    setFailure("");
    clearRefusal();
  }

  /** The refusal of what was written, for the form to explain in its place. The second one is only given in production. */
  async function save(): Promise<ApiError | null> {
    const [sent, base] = [request(values), request(draft?.base ?? current)];
    const over = (latest: OrganizationApplication): RequestInit => ({ method: "PUT", body: JSON.stringify({ ...sent, version: version(latest) }) });
    setSending(true);
    setSaved(false);
    setFailure("");
    try {
      const now = await change(action, over(application), {
        isMade: (latest) => isStored(stored(latest), sent),
        // Not over what makes the same change do something else: that has to be seen before.
        again: (latest) => latest.inTesting === application.inTesting && latest.isActive === application.isActive && isStored(stored(latest), base) ? over(latest) : null
      });
      if (now) {
        setDraft({ inTesting: now.inTesting, isActive: now.isActive, base: current, values: read(now) });
        setSaved(true);
        // Its connection has a version of its own, which going to production does not move.
        setSavedInProduction(application.inTesting && !now.inTesting);
      }
    } catch (error) {
      if (error instanceof ApiError && (error.code === "VALIDATION_FAILED" || error.code === "ADDRESS_NOT_IN_VERIFIED_DOMAIN")) {
        // The page still shows it in testing: what it became is told once it is read.
        if (error.code === "ADDRESS_NOT_IN_VERIFIED_DOMAIN" && application.inTesting) void reread();
        return error;
      }
      setFailure(describeApplicationError(error));
    } finally {
      setSending(false);
    }
    return null;
  }

  return {
    values, edit, save, sending, saved, failure, refusal, setFailure,
    /** That it went to production, unseen by this page, before what was saved. */
    savedInProduction,
    /** What to know before saving what is written. */
    notices: draft && unsaved ? [draft.isKept ? "Tu sesión terminó antes de guardar. Esto es lo que habías escrito: revísalo y guarda." : null, stateNotice(draft, application)].filter((text) => text !== null) : [],
    /** Somebody else changed the same while it was being written. */
    outdated: moved && !sending,
    discard: () => { setDraft(null); clearRefusal(); }
  };
}

export type ApplicationFormState = Pick<ReturnType<typeof useApplicationForm>, "sending" | "saved" | "failure" | "refusal" | "outdated" | "notices" | "discard">;
