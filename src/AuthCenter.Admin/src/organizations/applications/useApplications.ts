import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { apiRequest, ApiError } from "../../api/client";
import type { OrganizationApplication, OrganizationApplicationList } from "../../api/types";
import { organizationKey } from "../organizations";
import { useOrganization, useOrganizationChanges } from "../useOrganization";
import { applicationKey, applicationsKey, applicationsUrl, describeApplicationError, isStored } from "./applications";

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

/** Changes to one application. See useOrganizationChanges. */
export function useApplicationChanges(applicationId: string) {
  const { organization } = useOrganization();
  const { attempt, refusal, clearRefusal } = useOrganizationChanges(describeApplicationError);
  const queryClient = useQueryClient();
  const key = applicationKey(organization.id, applicationId);
  const url = `${applicationsUrl(organization.id)}/${applicationId}`;

  /** The application as the change left it, with its new versions; null when it was refused. */
  async function change(action: "" | "/connection" | "/activate" | "/deactivate", request: RequestInit): Promise<OrganizationApplication | null> {
    let changed = null as OrganizationApplication | null;
    await attempt(async () => {
      changed = await apiRequest<OrganizationApplication>(url + action, request);
      // A reading that began before would bring the previous one back.
      await queryClient.cancelQueries({ queryKey: key });
      queryClient.setQueryData(key, changed);
      void queryClient.invalidateQueries({ queryKey: applicationsKey(organization.id), exact: true });
    });
    return changed;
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

  /** What is known of it now, also inside a change that began before. */
  const latest = () => queryClient.getQueryData<OrganizationApplication>(key);

  return { change, rotateSecret, latest, refusal, clearRefusal };
}

const same = (one: unknown, other: unknown) => JSON.stringify(one) === JSON.stringify(other);

/**
 * What a form is changing of the application. What is being written is not lost when the application
 * is read again, but it is not saved over what somebody else changed there either.
 */
export function useApplicationForm<T extends object>(application: OrganizationApplication, valuesOf: (application: OrganizationApplication) => T) {
  const { change, latest, refusal, clearRefusal } = useApplicationChanges(application.id);
  const current = valuesOf(application);
  const [draft, setDraft] = useState<{ base: T; values: T } | null>(null);
  const [sending, setSending] = useState(false);
  const [saved, setSaved] = useState(false);
  const [failure, setFailure] = useState("");
  // Saved, or written back as it was.
  if (draft && same(draft.values, current)) setDraft(null);

  const values = draft?.values ?? current;
  function edit(changes: Partial<T>): void {
    setDraft({ base: draft?.base ?? current, values: { ...values, ...changes } });
    setSaved(false);
    setFailure("");
    clearRefusal();
  }

  /** The refusal of what was written, for the form to explain in its place. */
  async function save(action: "" | "/connection", values: Partial<OrganizationApplication>, version: number): Promise<ApiError | null> {
    setSending(true);
    setSaved(false);
    setFailure("");
    try {
      const changed = await change(action, { method: "PUT", body: JSON.stringify({ ...values, version }) });
      const now = changed ?? latest();
      // It may be refused only because it had already arrived, and its answer was lost.
      if (!now || (!changed && !isStored(now, values))) return null;
      setDraft({ base: current, values: valuesOf(now) });
      clearRefusal();
      setSaved(true);
    } catch (error) {
      if (error instanceof ApiError && error.code === "VALIDATION_FAILED") return error;
      setFailure(describeApplicationError(error));
    } finally {
      setSending(false);
    }
    return null;
  }

  return {
    values, edit, save, sending, saved, failure, refusal, setFailure,
    /** Somebody else changed the same while it was being written. */
    outdated: draft !== null && !sending && !same(draft.base, current),
    discard: () => { setDraft(null); clearRefusal(); }
  };
}

export type ApplicationFormState = Pick<ReturnType<typeof useApplicationForm>, "sending" | "saved" | "failure" | "refusal" | "outdated" | "discard">;
