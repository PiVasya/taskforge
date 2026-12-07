export const PROFILE_SECTIONS = Object.freeze([
  { key: 'profile', label: 'Профиль' },
  { key: 'access', label: 'Роли и группы' },
  { key: 'integrations', label: 'Интеграции' },
  { key: 'activity', label: 'Активность' },
  { key: 'management', label: 'Управление' },
]);

export const ACTIVITY_KINDS = Object.freeze([
  { key: 'code', label: 'Код' }, { key: 'sql', label: 'SQL' },
  { key: 'image', label: 'Изображения' }, { key: 'test', label: 'Тесты' },
  { key: 'math', label: 'Математика' }, { key: 'audit', label: 'Начисления' },
]);

export const profileForm = user => ({
  login: user?.login || '', email: user?.email || '', firstName: user?.firstName || '',
  lastName: user?.lastName || '', phoneNumber: user?.phoneNumber || '',
  profilePictureUrl: user?.profilePictureUrl || '', bio: user?.bio || '',
  role: user?.role || 'User', accountType: user?.accountType || 'human',
});

export function updateProfileDraft(draft, baseline, patch) {
  const next = { ...draft };
  for (const [key, value] of Object.entries(patch)) {
    if (!Object.hasOwn(baseline, key)) continue;
    if (value === baseline[key]) delete next[key];
    else next[key] = value;
  }
  return next;
}

export function profilePayload(form) {
  // Identity ignores null fields but clears phone/avatar for an empty string.
  return profileForm(form);
}

// Only the selected heavy section is subscribed to. The identity/rating/role
// summary is always independent of integrations and submission history.
export function profileRequests(section, activityKind) {
  return {
    groups: section === 'access',
    operations: section === 'access' || section === 'management',
    minecraft: section === 'integrations',
    activity: section === 'activity' && ACTIVITY_KINDS.some(kind => kind.key === activityKind && kind.key !== 'audit'),
    audit: section === 'activity' && activityKind === 'audit',
  };
}

export function loadProfileActivity(api, userId, kind) {
  switch (kind) {
    case 'code': case 'sql': return api.getUserSolutions(userId, { take: 10, kind });
    case 'image': return api.getUserImageSolutions(userId, { take: 10 });
    case 'test': return api.getUserTaskTestAttempts(userId, { take: 10 });
    case 'math': return api.getUserMathAttempts(userId, { take: 10 });
    default: throw new Error('Неизвестный тип активности');
  }
}
