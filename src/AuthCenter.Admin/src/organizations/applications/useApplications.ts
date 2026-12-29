import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { useOutletContext } from "react-router-dom";
import { apiRequest, ApiError } from "../../api/client";
import type { OrganizationApplication, OrganizationApplicationList } from "../../api/types";
import { organizationKey } from "../organizations";
import { type OrganizationContext, useOrganization, useOrganizationChanges } from "../useOrganization";
import { applicationKey, applicationsKey, applicationsUrl, describeApplicationError, isStored } from "./applications";

/** What the pages of an application get, besides what those of its organization do. */
export interface ApplicationContext extends OrganizationContext {
  application: OrganizationApplication;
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

/** Changes to one application. See useOrganizationChanges. */
export function useApplicationChanges(applicationId: string, describe = describeApplicationError) {
  const { organization } = useOrganization();
  const { attempt, refusal, clearRefusal } = useOrganizationChanges(describe);
  const queryClient = useQueryClient();
  const key = applicationKey(organization.id, applicationId);
  const url = `${applicationsUrl(organization.id)}/${applicationId}`;

  /**
   * The application as the change left it, with its new versions; null when it was refused. A save
   * whose answer was lost is later in conflict with itself: with what was sent, it is told apart.
   */
  async function change(action: "" | "/connection" | "/activate" | "/deactivate" | "/promote", request: RequestInit, sent?: Partial<OrganizationApplication>): Promise<OrganizationApplication | null> {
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
      void queryClient.invalidateQueries({ queryKey: applicationsKey(organization.id), exact: true });
    });
    const latest = queryClient.getQueryData<OrganizationApplication>(key);
    if (!conflict || !sent || !latest || !isStored(latest, sent)) return changed;
    clearRefusal();
    return latest;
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

/** A part of the application that a form changes. */
export interface ApplicationPart<T> {
  /** As it is written, from what is stored. */
  read: (application: OrganizationApplication) => T;
  /** What is sent of what is written. */
  request: (values: T) => Partial<OrganizationApplication>;
}

/**
 * What a form is changing of the application. What is being written is not lost when the application
 * is read again, but it is not saved over what somebody else changed there either. Both are compared
 * by what would be sent: spaces and blank lines are not a change.
 */
export function useApplicationForm<T extends object>(application: OrganizationApplication, { read, request }: ApplicationPart<T>) {
  const { change, refusal, clearRefusal } = useApplicationChanges(application.id);
  const current = read(application);
  const [draft, setDraft] = useState<{ base: T; values: T } | null>(null);
  const [sending, setSending] = useState(false);
  const [saved, setSaved] = useState(false);
  const [failure, setFailure] = useState("");
  const moved = draft !== null && !isStored(application, request(draft.base));
  // Nothing is being changed: it is as it was, or was until it changed elsewhere.
  if (draft && (same(draft.values, current) || (moved && same(request(draft.values), request(draft.base))))) setDraft(null);
  // A save without an answer had arrived. It stays as it is written, over what is stored now: the person may be in the middle of a line.
  else if (moved && isStored(application, request(draft.values))) setDraft({ base: current, values: draft.values });

  const values = draft?.values ?? current;
  function edit(changes: Partial<T>): void {
    setDraft({ base: draft?.base ?? current, values: { ...values, ...changes } });
    setSaved(false);
    setFailure("");
    clearRefusal();
  }

  /** The refusal of what was written, for the form to explain in its place. The second one is only given in production. */
  async function save(action: "" | "/connection", version: number): Promise<ApiError | null> {
    const sent = request(values);
    setSending(true);
    setSaved(false);
    setFailure("");
    try {
      const now = await change(action, { method: "PUT", body: JSON.stringify({ ...sent, version }) }, sent);
      if (now) {
        setDraft({ base: current, values: read(now) });
        setSaved(true);
      }
    } catch (error) {
      if (error instanceof ApiError && (error.code === "VALIDATION_FAILED" || error.code === "ADDRESS_NOT_IN_VERIFIED_DOMAIN")) return error;
      setFailure(describeApplicationError(error));
    } finally {
      setSending(false);
    }
    return null;
  }

  return {
    values, edit, save, sending, saved, failure, refusal, setFailure,
    /** What is written is not what is stored. */
    unsaved: draft !== null && !isStored(application, request(values)),
    /** Somebody else changed the same while it was being written. */
    outdated: moved && !sending,
    discard: () => { setDraft(null); clearRefusal(); }
  };
}

export type ApplicationFormState = Pick<ReturnType<typeof useApplicationForm>, "sending" | "saved" | "failure" | "refusal" | "outdated" | "discard">;
