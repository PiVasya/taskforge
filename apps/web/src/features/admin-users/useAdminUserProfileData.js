import useQuery from '../../hooks/useQuery';
import { getAdminUser } from '../../api/adminUsers';
import { getAdminUserRatingSummary, getAdminRatingAudit, getAdminUserGroupIds, getUserSolutions, getUserImageSolutions } from '../../api/admin';
import { getFeatureRoles } from '../../api/featureRoles';
import { getAdminGroups } from '../../api/groups';
import { getAccountOperations } from '../../api/accountIntelligence';
import { getAdminMinecraftUserRating } from '../../api/adminMinecraftLinks';
import { getUserTaskTestAttempts } from '../../api/taskTestAttempts';
import { getUserMathAttempts } from '../../api/mathTaskAttempts';
import { profileRequests, loadProfileActivity } from './profileModel.mjs';

const activityApi = { getUserSolutions, getUserImageSolutions, getUserTaskTestAttempts, getUserMathAttempts };
export const userProfileKey = userId => ['admin-user-profile', userId];

export default function useAdminUserProfileData(userId, section, activityKind) {
  const key = userProfileKey(userId);
  const requests = profileRequests(section, activityKind);
  // Use TaskForge's auth-scoped cache. Keys include the user and, for history,
  // the solution kind; responses cannot populate another user's active view.
  const options = { staleTime: 0, retry: 0 };
  const profile = useQuery({ ...options, queryKey: [...key, 'profile'], queryFn: () => getAdminUser(userId), enabled: !!userId });
  const rating = useQuery({ ...options, queryKey: [...key, 'rating'], queryFn: () => getAdminUserRatingSummary(userId), enabled: !!userId });
  const roles = useQuery({ ...options, queryKey: [...key, 'roles'], queryFn: getFeatureRoles, enabled: !!userId });
  const visible = Boolean(userId && profile.data && !profile.isError);
  const groups = useQuery({ ...options, queryKey: [...key, 'groups'], enabled: visible && requests.groups,
    queryFn: async () => { const [items, ids] = await Promise.all([getAdminGroups(), getAdminUserGroupIds(userId)]); return { items, ids }; } });
  const operations = useQuery({ ...options, queryKey: [...key, 'operations'], enabled: visible && requests.operations,
    queryFn: () => getAccountOperations({ userId, take: 20 }) });
  const minecraft = useQuery({ ...options, queryKey: [...key, 'minecraft'], enabled: visible && requests.minecraft,
    queryFn: () => getAdminMinecraftUserRating(userId) });
  const activity = useQuery({ ...options, queryKey: [...key, 'activity', activityKind], enabled: visible && requests.activity,
    queryFn: () => loadProfileActivity(activityApi, userId, activityKind) });
  const audit = useQuery({ ...options, queryKey: [...key, 'audit'], enabled: visible && requests.audit,
    queryFn: () => getAdminRatingAudit(userId) });
  return { profile, rating, roles, groups, operations, minecraft, activity, audit };
}
