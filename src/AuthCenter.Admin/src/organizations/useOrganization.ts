import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { useOutletContext } from "react-router-dom";
import type { Organization } from "../api/types";
import { describeError, homeKey, isNoLongerMember, isOutdated, organizationKey } from "./organizations";

/** Why the person stops seeing an organization they had open. */
export type Departure = "notMember" | "left" | "closed";

/** A secret that the server shows only once. */
export interface NewSecret {
  applicationId: string;
  value: string;
}

export interface OrganizationContext {
  organization: Organization;
  /** An administrator of an active organization; anyone else sees no controls. */
  canManage: boolean;
  /** Leaves the organization's pages and drops what is known about it. */
  depart: (departure: Departure) => void;
  /** Only in memory, from the page that got it to the one that shows it. */
  secret: NewSecret | null;
  showSecret: (secret: NewSecret | null) => void;
}

/** The organization of the page, from the shell around it. */
export function useOrganization(): OrganizationContext {
  return useOutletContext<OrganizationContext>();
}

/** Leaves the organization's pages when reading one of them answers that the person no longer belongs to it. */
export function useMembershipLoss(error: unknown): boolean {
  const { depart } = useOrganization();
  const lost = isNoLongerMember(error);
  useEffect(() => { if (lost) depart("notMember"); }, [depart, lost]);
  return lost;
}

/** Changes to the open organization: a refusal that proves the page outdated reads everything again. */
export function useOrganizationChanges(describe = describeError) {
  const { organization, depart } = useOrganization();
  const queryClient = useQueryClient();
  const [refusal, setRefusal] = useState("");

  async function refresh(): Promise<void> {
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: organizationKey(organization.id) }),
      queryClient.invalidateQueries({ queryKey: homeKey })
    ]);
  }

  /** Whether it was made. The failures that can be corrected on the spot (the password, the connection) are thrown. */
  async function attempt(change: () => Promise<void>): Promise<boolean> {
    setRefusal("");
    try {
      await change();
      return true;
    } catch (error) {
      if (isNoLongerMember(error)) {
        depart("notMember");
        return false;
      }
      if (!isOutdated(error)) throw error;
      await refresh();
      setRefusal(describe(error));
      return false;
    }
  }

  return { attempt, refresh, refusal, clearRefusal: () => setRefusal("") };
}
