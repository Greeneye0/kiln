// /profiles: dedicated Profiles page (optional top-bar tab, hidden by default in Settings > General > Tabs).
// Reuses ProfilesCard and CruciblePacksCard so every action matches Settings > Mods & profiles.
import { ProfilesCard } from "../components/ProfilesSettings";
import { CruciblePacksCard } from "../crucible/Profiles";
import { useCrucibleOn } from "../crucible/state";
import { Page } from "../ui";

export default function ProfilesPage() {
  const crucible = useCrucibleOn();
  return (
    <Page className="k-profiles-page">
      <ProfilesCard standalone />
      {crucible && <CruciblePacksCard />}
    </Page>
  );
}
