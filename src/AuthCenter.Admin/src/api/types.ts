export interface ApiEnvelope<T> {
  success: boolean;
  data?: T;
  errorCode?: string;
  message?: string;
  details?: string[];
  /** The request's trace, to quote to support. */
  traceId?: string | null;
}

export interface PagedResult<T> {
  items: T[];
  totalCount: number;
  page: number;
  pageSize: number;
  totalPages: number;
}

export interface SessionUser {
  id: string;
  name: string | null;
  email: string | null;
  applications: string[];
  roles: string[];
  permissions: string[];
}

export interface SessionResponse {
  user: SessionUser;
  csrfToken: string;
}

export interface UserSummary {
  /** Sent back on update; a newer version on the server answers 409. */
  version?: number;
  id: string;
  fullName: string;
  email: string;
  pictureUrl: string | null;
  isActive: boolean;
  isExternalUser: boolean;
  hasLocalPassword: boolean;
  mustChangePassword: boolean;
  mfaEnabled: boolean;
  createdAt: string;
  lastLoginAt: string | null;
  roles: string[];
  applications: string[];
  applicationAccesses: UserApplicationAccess[];
  applicationAssignments: UserApplicationAssignment[];
  roleAssignments: UserRoleAssignment[];
  groupMemberships: UserGroupMembership[];
}

export interface UserApplicationAccess {
  applicationId: string;
  applicationCode: string;
  applicationName: string;
  isActive: boolean;
  createdAt: string;
  revokedAt: string | null;
}

export interface InheritedAccessSource { groupId: string; groupName: string; isActive: boolean; }
export interface UserApplicationAssignment { applicationId: string; applicationCode: string; applicationName: string; isApplicationActive: boolean; isDirect: boolean; directAccessStatus: "Active" | "Pending" | "Revoked" | null; isEffective: boolean; inheritedFromGroups: InheritedAccessSource[]; }
export interface UserRoleAssignment { roleId: string; roleName: string; applicationId: string | null; applicationCode: string | null; isRoleActive: boolean; isSystemRole: boolean; isDirect: boolean; isEffective: boolean; inheritedFromGroups: InheritedAccessSource[]; }
export interface UserGroupMembership { groupId: string; groupName: string; isGroupActive: boolean; addedAt: string; }
export interface UserProfile { userId: string; isValid: boolean; missingRequiredAttributes: string[]; attributes: UserProfileAttributeValue[]; }
export interface UserProfileAttributeValue { key: string; value: string | number | boolean; isDefault: boolean; }
export interface ProfileAttributeDefinition { id: string; version?: number; key: string; displayName: string; description: string | null; dataType: "String" | "Integer" | "Decimal" | "Boolean" | "Date" | "DateTime"; isRequired: boolean; isActive: boolean; defaultValue: string | number | boolean | null; minLength: number | null; maxLength: number | null; minimumNumber: number | null; maximumNumber: number | null; validationPattern: string | null; allowedValues: Array<string | number | boolean>; createdAt: string; updatedAt: string | null; }

export interface ApplicationBranding {
  applicationCode: string;
  displayName: string;
  primaryColor: string;
  backgroundColor: string;
  logoUrl: string | null;
  supportUrl: string | null;
  privacyUrl: string | null;
  termsUrl: string | null;
}

export type ApplicationRegistrationMode = "Closed" | "Open" | "InviteOnly" | "ApprovalRequired";

export interface ApplicationRegistrationSettings {
  registrationMode: ApplicationRegistrationMode;
  allowGoogleLogin: boolean;
  allowMicrosoftLogin: boolean;
  allowGitHubLogin: boolean;
  allowAppleLogin: boolean;
  allowMagicLink: boolean;
  allowPasswordLogin: boolean;
  requireEmailConfirmation: boolean;
  requireMfa: boolean;
  allowedEmailDomains: string | null;
  defaultRoleId: string | null;
}

export interface ApplicationSummary {
  /** Sent back on update; a newer version on the server answers 409. */
  version?: number;
  id: string;
  code: string;
  name: string;
  description: string | null;
  isActive: boolean;
  createdAt: string;
  updatedAt: string | null;
  registrationSettings?: ApplicationRegistrationSettings | null;
  branding: ApplicationBranding | null;
  /** The organization that owns it; without one, it is internal. */
  organizationId?: string | null;
  organizationName?: string | null;
}

export interface RoleSummary {
  /** Sent back on update; a newer version on the server answers 409. */
  version?: number;
  id: string;
  name: string;
  description: string | null;
  applicationSystemId: string | null;
  isSystemRole: boolean;
  isActive: boolean;
  createdAt: string;
  permissions: string[];
}

export interface PermissionSummary {
  /** Sent back on update; a newer version on the server answers 409. */
  version?: number;
  id: string;
  applicationSystemId: string;
  code: string;
  name: string;
  description: string | null;
  isActive: boolean;
  createdAt: string;
}

export interface DirectoryGroupApplication {
  id: string;
  code: string;
  name: string;
}

export interface DirectoryGroupRole {
  id: string;
  name: string;
  applicationSystemId: string;
  applicationCode: string;
}

export interface DirectoryGroupSummary {
  /** Sent back on update; a newer version on the server answers 409. */
  version?: number;
  id: string;
  name: string;
  description: string | null;
  isActive: boolean;
  createdAt: string;
  updatedAt: string | null;
  memberCount: number;
  /** Active group rules decide the members; the API refuses manual changes (GROUP_MANAGED_BY_RULES). */
  isRuleManaged?: boolean;
  applications: DirectoryGroupApplication[];
  roles: DirectoryGroupRole[];
}

export interface DirectoryGroupMember {
  userId: string;
  fullName: string;
  email: string;
  isActive: boolean;
  addedAt: string;
}

export interface AuditLogEntry {
  id: string;
  userId: string | null;
  /** The actor's email and name while the account exists. */
  userEmail?: string | null;
  userName?: string | null;
  applicationCode: string | null;
  action: string;
  entityName: string | null;
  entityId: string | null;
  ipAddress?: string | null;
  userAgent?: string | null;
  metadataJson?: string | null;
  traceId: string | null;
  createdAt: string;
}

export type EventDeliveryStatus = "pending" | "delivered" | "dead-letter";

export interface EventDelivery {
  id: string;
  eventId: string;
  eventType: string;
  hookId: string;
  hookName: string;
  status?: EventDeliveryStatus;
  attemptCount: number;
  createdAt?: string;
  nextAttemptAt: string | null;
  deliveredAt: string | null;
  deadLetteredAt: string | null;
  lastError: string | null;
  /** The signed JSON body; only in the detail of one delivery. */
  payload?: string | null;
}

export interface EventHook {
  id: string;
  applicationSystemId: string | null;
  applicationName: string | null;
  name: string;
  url: string;
  eventTypes: string[];
  isVerified: boolean;
  isActive: boolean;
  createdAt: string;
  verifiedAt: string | null;
  version: number;
  /** Until when the secret replaced by the last rotation still signs deliveries. */
  previousSecretExpiresAt: string | null;
}

export interface EventTypeInfo {
  type: string;
  category: string;
}

export interface EventHookSecret {
  id: string;
  secret: string;
  isVerified: boolean;
  previousSecretExpiresAt: string | null;
}

export interface OAuthClientSummary {
  /** Sent back on update; a newer version on the server answers 409. */
  version?: number;
  id: string;
  applicationSystemId: string;
  applicationCode: string;
  applicationName: string;
  /** The organization that owns its application. */
  organizationId?: string | null;
  organizationName?: string | null;
  clientId: string;
  displayName: string;
  clientType: 0 | 1;
  redirectUris: string[];
  allowedScopes: string[];
  grantTypes: string[];
  loginUrl: string;
  allowedCorsOrigins?: string[];
  postLogoutRedirectUris?: string[];
  backchannelLogoutUri?: string | null;
  backchannelLogoutSessionRequired?: boolean;
  accessTokenLifetimeSeconds: number;
  requirePkce: boolean;
  autoConsent: boolean;
  isActive: boolean;
  createdAt: string;
  updatedAt: string | null;
}

export interface OAuthClientCreated {
  client: OAuthClientSummary;
  clientSecret: string | null;
}

export interface OAuthClientSecret {
  clientSecret: string;
}

export type ProvisioningTokenStatus = "active" | "expired" | "revoked";

export interface ProvisioningTokenMetadata {
  id: string;
  applicationSystemId: string;
  applicationName: string;
  name: string;
  scopes: string[];
  status: ProvisioningTokenStatus;
  createdAt: string;
  expiresAt: string;
  lastUsedAt: string | null;
  revokedAt: string | null;
}

export interface ScimRequestCounts {
  total: number;
  failed: number;
}

export interface ScimFailureSummary {
  statusCode: number;
  scimType: string | null;
  count: number;
  lastAt: string;
  lastDetail: string | null;
}

/** How a provisioning token's SCIM integration is doing, from the requests it made (never their payloads). */
export interface ScimDiagnostics {
  tokenId: string;
  lastUsedAt: string | null;
  lastSucceededAt: string | null;
  lastFailedAt: string | null;
  last24Hours: ScimRequestCounts;
  last7Days: ScimRequestCounts;
  failures: ScimFailureSummary[];
}

export interface ScimRequestLogEntry {
  id: string;
  createdAt: string;
  method: string;
  path: string;
  statusCode: number;
  scimType: string | null;
  detail: string | null;
  durationMs: number;
  traceId: string | null;
}

export interface ProvisioningTokenCreated {
  id: string;
  token: string;
  scopes: string[];
  expiresAt: string;
}

export interface AccessPolicyVersion {
  id: string;
  applicationSystemId: string;
  versionNumber: number;
  status: "Draft" | "Published" | "Archived";
  ruleCount: number;
  createdAt: string;
  publishedAt: string | null;
}

export interface AccessPolicyRule {
  /** Sent back on update; a newer version on the server answers 409. */
  version?: number;
  id: string;
  applicationSystemId: string;
  policyVersionId: string;
  policyVersionNumber: number;
  policyVersionStatus: "Draft" | "Published" | "Archived";
  applicationCode: string;
  userId: string | null;
  userEmail: string | null;
  directoryGroupId: string | null;
  directoryGroupName: string | null;
  name: string;
  priority: number;
  action: "Allow" | "Deny";
  mfaRequirement: "Optional" | "Required";
  allowTrustedDeviceBypass: boolean;
  includedIpCidrs: string[];
  excludedIpCidrs: string[];
  activeFromUtc: string | null;
  activeUntilUtc: string | null;
  activeDaysUtc: string[];
  dailyStartTimeUtc: string | null;
  dailyEndTimeUtc: string | null;
  minimumRiskLevel: string | null;
  maximumRiskLevel: string | null;
  requiredAssuranceLevel: "Password" | "Mfa" | "PhishingResistant";
  isActive: boolean;
  createdAt: string;
  updatedAt: string | null;
}

export interface AccessPolicySimulation {
  isAllowed: boolean;
  requireMfa: boolean;
  allowTrustedDeviceBypass: boolean;
  requiredAssuranceLevel: string;
  matchedRuleId: string | null;
  matchedRuleName: string | null;
  decisionReason: string;
  policyVersionId: string | null;
  policyVersionNumber: number | null;
  policyVersionStatus: string | null;
  ruleEvaluations: Array<{ ruleId: string; ruleName: string; priority: number; matched: boolean; reasons: string[] }>;
}

export interface ProfileMapping {
  id: string;
  applicationSystemId: string;
  applicationName: string;
  sourceSystem: string;
  sourcePath: string;
  targetAttributeDefinitionId: string;
  targetAttributeName: string;
  isAuthoritative: boolean;
  isActive: boolean;
  createdAt: string;
  version: number;
}

export interface ProfileMappingSimulation {
  isValid: boolean;
  sourcePath: string;
  targetAttributeName: string;
  value: unknown;
  errors: string[];
}

export type GroupRuleScalar = string | number | boolean;
/** A value of the attribute's type; a list of them for the in operator, true for exists. */
export type GroupRuleExpectedValue = GroupRuleScalar | GroupRuleScalar[];

export interface DynamicGroupRule {
  id: string;
  directoryGroupId: string;
  groupName: string;
  profileAttributeDefinitionId: string;
  attributeName: string;
  operator: string;
  expectedValue: GroupRuleExpectedValue;
  isActive: boolean;
  createdAt: string;
  version: number;
}

export interface GroupRulePreviewUser {
  id: string;
  email: string;
  fullName: string;
}

export interface GroupRulePreview {
  ruleId: string;
  users: PagedResult<GroupRulePreviewUser>;
}

export type FederationProtocol = "Oidc" | "Saml2";
export type AccountLinkingMode = "Disabled" | "VerifiedEmail";

export interface FederationProvider {
  id: string;
  applicationSystemId: string;
  name: string;
  protocol: FederationProtocol;
  issuer: string;
  discoveryEndpoint: string | null;
  clientId: string | null;
  oidcCallbackUrl: string | null;
  hasClientSecret: boolean;
  samlSingleSignOnUrl: string | null;
  samlSigningCertificateThumbprint: string | null;
  jitProvisioningEnabled: boolean;
  accountLinkingMode: AccountLinkingMode;
  /** OIDC only: the upstream must assert email_verified (otherwise only its routed domains are trusted). */
  requireVerifiedEmail?: boolean;
  /** An MFA reported by the upstream satisfies AuthCenter's MFA. */
  trustUpstreamMfa?: boolean;
  groupsClaim?: string | null;
  groupMappings?: FederationGroupMapping[];
  isActive: boolean;
  version: number;
}

export interface FederationGroupMapping {
  upstreamValue: string;
  directoryGroupId: string;
  directoryGroupName: string | null;
}

export interface FederationServiceProvider {
  oidcCallbackUrl: string | null;
  samlEntityId: string | null;
  samlAssertionConsumerServiceUrl: string | null;
}

export type FederationCheckStatus = "Pass" | "Warning" | "Fail";

export interface FederationConnectionTest {
  providerId: string;
  protocol: FederationProtocol;
  succeeded: boolean;
  checks: { name: string; status: FederationCheckStatus; detail: string }[];
}

export interface FederationRoutingRule {
  id: string;
  federationProviderId: string;
  providerName: string;
  applicationSystemId: string;
  priority: number;
  emailDomain: string | null;
  directoryGroupId: string | null;
  profileAttributeDefinitionId: string | null;
  expectedProfileValueJson: string | null;
  isActive: boolean;
  version: number;
}

export interface FederationRouteResult {
  providerId: string;
  providerName: string;
  protocol: FederationProtocol;
  matchedRuleId?: string | null;
  matchedRulePriority?: number | null;
}

export interface AdminMetadata {
  errorCodes: Record<string, string>;
  stepUpPurposes: Record<string, string>;
  operationPermissions: Record<string, string>;
  maximumPageSize: number;
  environmentName: string;
}

export interface VersionManifest {
  version: string;
  commit: string | null;
  adminFrontendBasePath: string;
  contractVersion: number;
}

export interface AdminDashboard {
  generatedAt: string;
  activeUsers: number;
  inactiveUsers: number;
  activeApplications: number;
  activeGroups: number;
  pendingAccessRequests: number;
  activeAccessReviews: number;
  overdueAccessReviews: number;
  pendingAccessReviewItems: number;
  separationOfDutiesViolations: number;
  activeFederationProviders: number;
  expiringProvisioningTokens: number;
  unverifiedEventHooks: number;
  deadLetterDeliveries: number;
  failedLoginsLast24Hours: number;
  highRiskObservationsLast24Hours: number;
}

export interface ApiScope {
  id: string;
  name: string;
  displayName: string;
  description: string | null;
}

export interface ApiResource {
  /** Sent back on update; a newer version on the server answers 409. */
  version?: number;
  id: string;
  applicationSystemId: string;
  applicationCode: string;
  applicationName: string;
  /** RFC 8707 resource indicator; also the audience of the access tokens. */
  identifier: string;
  displayName: string;
  description: string | null;
  isActive: boolean;
  scopes: ApiScope[];
  createdAt: string;
  updatedAt: string | null;
}

export interface SamlCertificate {
  pem: string;
  subject: string;
  thumbprintSha256: string;
  notBefore: string;
  notAfter: string;
}

export interface SamlAttributeMapping {
  name: string;
  /** email, name, userId, roles, permissions, groups or profile:<key>. */
  source: string;
}

/** An application that signs in with SAML, AuthCenter being its identity provider. */
export interface SamlServiceProvider {
  version: number;
  id: string;
  applicationSystemId: string;
  applicationCode: string;
  applicationName: string;
  name: string;
  entityId: string;
  assertionConsumerServiceUrls: string[];
  singleLogoutServiceUrl: string | null;
  nameIdFormat: string;
  signingCertificate: SamlCertificate | null;
  requireSignedRequests: boolean;
  encryptionCertificate: SamlCertificate | null;
  encryptAssertions: boolean;
  signResponse: boolean;
  attributes: SamlAttributeMapping[];
  allowIdpInitiated: boolean;
  defaultRelayState: string | null;
  launchUrl: string | null;
  assertionLifetimeMinutes: number;
  isActive: boolean;
  createdAt: string;
  updatedAt: string | null;
}

/** What a service provider's metadata says; nothing is saved until the form is. */
export interface SamlServiceProviderMetadata {
  entityId: string;
  assertionConsumerServiceUrls: string[];
  singleLogoutServiceUrl: string | null;
  nameIdFormat: string | null;
  signingCertificate: string | null;
  encryptionCertificate: string | null;
  requireSignedRequests: boolean;
  warnings: string[];
}

export interface SamlIdentityProvider {
  isConfigured: boolean;
  problem: string | null;
  entityId: string;
  metadataUrl: string;
  singleSignOnUrl: string;
  singleLogoutUrl: string;
  certificate: SamlCertificate | null;
  nameIdFormats: string[];
  attributeSources: string[];
}

/** A user as governance shows them: owners, requesters, reviewers. */
export interface GovernanceUser {
  id: string;
  fullName: string;
  email: string;
  isActive: boolean;
}

export interface ApplicationGovernance {
  applicationSystemId: string;
  applicationCode: string;
  applicationName: string;
  accessRequestsEnabled: boolean;
  owners: GovernanceUser[];
  /** 0 until the settings are first saved. */
  version: number;
}

export type AccessRequestStatus = "Pending" | "Approved" | "Rejected" | "Cancelled" | "Expired";
export type AccessRequestSource = "Portal" | "Registration" | "Administrator";

export interface AccessRequest {
  id: string;
  requester: GovernanceUser;
  applicationSystemId: string;
  applicationCode: string;
  applicationName: string;
  roleId: string | null;
  roleName: string | null;
  source: AccessRequestSource;
  status: AccessRequestStatus;
  justification: string | null;
  createdAt: string;
  expiresAt: string | null;
  decidedAt: string | null;
  decidedBy: GovernanceUser | null;
  decisionComment: string | null;
  version: number;
}

export interface SeparationOfDutiesRole {
  id: string;
  name: string;
  applicationSystemId: string | null;
  applicationCode: string | null;
  isActive: boolean;
}

export interface SeparationOfDutiesRule {
  id: string;
  name: string;
  description: string | null;
  firstRole: SeparationOfDutiesRole;
  secondRole: SeparationOfDutiesRole;
  isActive: boolean;
  violationCount: number;
  createdAt: string;
  updatedAt: string | null;
  version: number;
}

export interface SeparationOfDutiesHolding {
  roleId: string;
  roleName: string;
  applicationCode: string | null;
  direct: boolean;
  groups: string[];
}

export interface SeparationOfDutiesViolation {
  ruleId: string;
  ruleName: string;
  user: GovernanceUser;
  firstRole: SeparationOfDutiesHolding;
  secondRole: SeparationOfDutiesHolding;
}

export type AccessReviewStatus = "Active" | "Completed" | "Cancelled";
export type AccessReviewDecision = "Pending" | "Keep" | "Revoke";

export interface AccessReview {
  id: string;
  name: string;
  applicationSystemId: string;
  applicationCode: string;
  applicationName: string;
  status: AccessReviewStatus;
  createdAt: string;
  dueAt: string;
  completedAt: string | null;
  revokeUnreviewed: boolean;
  recurrenceMonths: number | null;
  previousCampaignId: string | null;
  totalItems: number;
  pendingItems: number;
  keptItems: number;
  revokedItems: number;
  remediationItems: number;
  reviewers: GovernanceUser[];
  version: number;
}

export interface AccessReviewItem {
  id: string;
  campaignId: string;
  user: GovernanceUser;
  hasDirectAccess: boolean;
  groups: string[];
  roles: string[];
  decision: AccessReviewDecision;
  decidedAt: string | null;
  decidedBy: GovernanceUser | null;
  decidedAutomatically: boolean;
  comment: string | null;
  outcome: string | null;
  remediationRequired: boolean;
  canDecide: boolean;
  version: number;
}

export type OrganizationRole = "Administrator" | "Reader";

export interface OrganizationSummary {
  id: string;
  name: string;
  status: "Active" | "Suspended";
  /** Of whoever asks. */
  role: OrganizationRole;
}

/** Where the organizations panel starts. */
export interface OrganizationHome {
  canCreate: boolean;
  /** Why creating one would be refused now. */
  creationBlockedCode: string | null;
  termsVersion: string | null;
  termsUrl: string | null;
  dataProcessingUrl: string | null;
  organizations: OrganizationSummary[];
}

export interface Organization extends OrganizationSummary {
  statusReason: string | null;
  createdAt: string;
  version: number;
}

export interface OrganizationMember {
  userId: string;
  fullName: string;
  email: string;
  role: OrganizationRole;
  /** Whether the account is active. */
  isActive: boolean;
  /** An active account whose access to the panel was not withdrawn. An administrator who cannot open it does not count as one. */
  canOpenPanel: boolean;
  joinedAt: string;
  version: number;
}

/** Web, with a server that keeps a secret, or in the browser, without one. */
export type ApplicationType = "Web" | "Browser";

export interface OrganizationApplicationSummary {
  id: string;
  name: string;
  type: ApplicationType;
  isActive: boolean;
  inTesting: boolean;
  /** How many have access to it. */
  people: number;
}

export interface OrganizationApplicationList {
  applications: OrganizationApplicationSummary[];
  maxPeopleInTesting: number;
  maxApplicationsIncludingInactive: number;
  /** Of whoever asks: also false for a reader and in a suspended organization. */
  canCreate: boolean;
}

/** Who enters: whoever has an account, or only those who are invited. */
export type ApplicationEntry = "Open" | "InviteOnly";

/** An address that production does not admit: without HTTPS, or in no proven domain of the organization. */
export interface ApplicationAddressProblem {
  address: string;
  reason: "NotHttps" | "DomainNotVerified";
}

/** How people sign in. A passkey is always admitted. */
export interface ApplicationAccess {
  entry: ApplicationEntry;
  allowPassword: boolean;
  allowEmailLink: boolean;
  requireMfa: boolean;
  /** In ASCII, as browsers send them; empty when any address may enter. */
  emailDomains: string[];
  /** For whoever enters without another one. */
  defaultRoleId: string | null;
}

/** How the sign-in looks. The logo is here even in testing, when whoever signs in is not shown it. */
export interface ApplicationAppearance {
  name: string;
  primaryColor: string;
  backgroundColor: string;
  logoUrl: string | null;
  supportUrl: string | null;
  privacyUrl: string | null;
  termsUrl: string | null;
}

export interface OrganizationApplication extends OrganizationApplicationSummary {
  clientId: string;
  /** Null when AuthCenter has no public address configured. */
  authority: string | null;
  scopes: string[];
  access: ApplicationAccess;
  appearance: ApplicationAppearance;
  redirectUris: string[];
  postLogoutRedirectUris: string[];
  allowedOrigins: string[];
  backchannelLogoutUri: string | null;
  maxPeopleInTesting: number;
  createdAt: string;
  /** Null while it is in testing. */
  productionAt: string | null;
  /** In testing, what is missing to go to production; in production, what a lost domain left behind, which keeps working. */
  productionProblems: ApplicationAddressProblem[];
  /** Sent back with how people sign in and with how it looks: both changes move it. */
  version: number;
  /** Sent back with the addresses. A new name and a new secret change it too. */
  connectionVersion: number;
}

export interface CreatedOrganizationApplication {
  application: OrganizationApplication;
  /** Shown only here; null for an application in the browser. */
  clientSecret: string | null;
}

/** Accepted ones are listed only while the person is in. */
export type OrganizationInvitationState = "Pending" | "Accepted" | "Expired";

/** To the team or to an application. It does not say whether the address had an account. */
export interface OrganizationInvitation {
  id: string;
  /** The one it was sent to; once accepted, the one that the person has now. */
  email: string;
  state: OrganizationInvitationState;
  /** In the team, an OrganizationRole; in an application, the name of the role, or null without one. */
  role: string | null;
  sentAt: string;
  expiresAt: string;
  acceptedAt: string | null;
}

export interface ApplicationPersonRole {
  id: string;
  name: string;
}

export interface ApplicationPerson {
  userId: string;
  fullName: string;
  email: string;
  roles: ApplicationPersonRole[];
  /** Since when they are in: a new date for whoever came back. */
  joinedAt: string;
  /** Null when no entry is known. */
  lastEntryAt: string | null;
}

export interface ApplicationPeople {
  people: ApplicationPerson[];
  /** In all the pages. */
  total: number;
  page: number;
  pageSize: number;
}

export interface ApplicationRole extends ApplicationPersonRole {
  /** How many of those who are in have it. */
  people: number;
  /** Whoever enters without an invitation that gives another one gets it. */
  isDefault: boolean;
}

/** Somebody, as far as the organization may know who they are. Whoever is out has a name and no address. */
export interface ActivityPerson {
  kind: "Person" | "Gone" | "AuthCenter";
  name: string | null;
  email: string | null;
}

export interface ActivityEvent {
  id: string;
  at: string;
  /** One of a list that may grow. */
  kind: string;
  succeeded: boolean;
  /** As it is called now; null when it is not of one application. */
  applicationName: string | null;
  /** Null when it was the person, or when nobody knows who was signing in as them. */
  actor: ActivityPerson | null;
  person: ActivityPerson | null;
  /** A role, several or a domain. In the team, an OrganizationRole. */
  detail: string | null;
}

/** The newest first. */
export interface OrganizationActivity {
  events: ActivityEvent[];
  /** What to ask for to get the ones before; null if there are none. */
  before: string | null;
}

/** Lost: it was proven, and its record is no longer found. */
export type OrganizationDomainState = "Pending" | "Verified" | "Lost";

export interface OrganizationDomain {
  id: string;
  /** As browsers send it: in ASCII and lower case. */
  name: string;
  /** The TXT record that proves it. */
  recordName: string;
  recordValue: string;
  state: OrganizationDomainState;
  verifiedAt: string | null;
  lostAt: string | null;
  /** How many reviews in a row did not find the record of a proven domain, or were not made while the organization was stopped for long. */
  failedChecks: number;
  nextCheckAt: string | null;
  /** When a proven domain with failed reviews stops being so if nothing changes. */
  losesOn: string | null;
}

export interface OrganizationDomainList {
  domains: OrganizationDomain[];
  /** Of whoever asks: also false for a reader and in a suspended organization. */
  canAdd: boolean;
}

export type OrganizationStatus = "Active" | "Suspended" | "Closed";

/** An organization as the administration console sees it. */
export interface OrganizationListItem {
  id: string;
  name: string;
  status: OrganizationStatus;
  /** Whether it has an administrator who can open the panel. */
  hasAdministrator: boolean;
  memberCount: number;
  applicationCount: number;
  createdAt: string;
}

export interface OrganizationDetail extends OrganizationListItem {
  /** Only while it is suspended. */
  statusReason: string | null;
  statusChangedAt: string | null;
  acceptedTermsVersion: string;
  members: OrganizationMember[];
  domains: Pick<OrganizationDomain, "name" | "state" | "verifiedAt" | "lostAt" | "losesOn">[];
  applications: (Pick<OrganizationApplication, "id" | "name" | "isActive" | "productionAt"> & { code: string })[];
}
