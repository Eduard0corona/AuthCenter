import { Link } from "react-router-dom";
import { Icon } from "../../components/Icon";
import { PageState } from "../../components/PageState";
import { LoadError } from "../LoadError";
import { useMembershipLoss, useOrganization } from "../useOrganization";
import { applicationState, limitReached } from "./applications";
import { useApplicationList } from "./useApplications";

export function ApplicationList() {
  const { organization, canManage } = useOrganization();
  const list = useApplicationList();
  const lost = useMembershipLoss(list.error);

  if (list.isPending || lost) return <PageState title="Cargando las aplicaciones" busy />;
  if (!list.data) return <LoadError title="No pudimos cargar las aplicaciones" error={list.error} onRetry={() => void list.refetch()} />;

  const { applications, maxPeopleInTesting, canCreate } = list.data;
  const base = `/${organization.id}/aplicaciones`;
  return (
    <section className="panel-applications" aria-labelledby="applications-title">
      <div className="panel-applications__heading">
        <h2 id="applications-title">Aplicaciones</h2>
        {canManage && canCreate ? <Link className="button" to={`${base}/nueva`}>Nueva aplicación</Link> : null}
      </div>
      {canManage && !canCreate ? <p className="alert alert--info">{limitReached(applications)}</p> : null}
      {applications.length ? (
        <ul className="panel-list" aria-labelledby="applications-title">
          {applications.map((application) => (
            <li key={application.id}>
              <Link className="module-card" to={`${base}/${application.id}`}>
                <span className="module-card__icon"><Icon name="apps" /></span>
                <span className="module-card__text"><strong>{application.name}</strong><span>{applicationState(application, maxPeopleInTesting)}</span></span>
                <Icon name="arrow" className="module-card__arrow" />
              </Link>
            </li>
          ))}
        </ul>
      ) : (
        <div className="panel-empty">
          <strong>Todavía no hay aplicaciones</strong>
          <p>{canManage ? "Registra tu web o tu app para que la gente entre en ella con su cuenta de AuthCenter." : "Aquí verás las webs y apps en las que la gente entra con su cuenta de AuthCenter."}</p>
        </div>
      )}
    </section>
  );
}
