import test from 'node:test';
import assert from 'node:assert/strict';
import { ACTIVITY_KINDS, PROFILE_SECTIONS, profileForm, updateProfileDraft, profilePayload, profileRequests, loadProfileActivity } from '../../src/features/admin-users/profileModel.mjs';

const baseline = profileForm({ login: 'sample', firstName: 'Иван', role: 'Editor', bio: 'existing', id: 'secret-id', assignedFeatureRoles: ['Editor'] });

test('profile opening never requests group lists, Minecraft balance, operations or history', () => {
  assert.deepEqual(profileRequests('profile', 'code'), {groups:false,operations:false,minecraft:false,activity:false,audit:false});
});
test('each management section enables only its own heavy requests', () => {
  for (const {key} of PROFILE_SECTIONS) {
    const request = profileRequests(key,'sql');
    assert.equal(request.groups,key==='access'); assert.equal(request.operations,key==='access'||key==='management');
    assert.equal(request.minecraft,key==='integrations'); assert.equal(request.activity,key==='activity'); assert.equal(request.audit,false);
  }
  assert.deepEqual(profileRequests('activity','audit'),{groups:false,operations:false,minecraft:false,activity:false,audit:true});
});
test('history uses one type-specific API per selection, limited to ten records', async () => {
  const calls=[];
  const api=Object.fromEntries(['getUserSolutions','getUserImageSolutions','getUserTaskTestAttempts','getUserMathAttempts'].map(name=>[name,(...args)=>{calls.push([name,...args]);return Promise.resolve([name]);}]));
  for (const {key} of ACTIVITY_KINDS.filter(x=>x.key!=='audit')) await loadProfileActivity(api,'user-1',key);
  assert.deepEqual(calls,[['getUserSolutions','user-1',{take:10,kind:'code'}],['getUserSolutions','user-1',{take:10,kind:'sql'}],['getUserImageSolutions','user-1',{take:10}],['getUserTaskTestAttempts','user-1',{take:10}],['getUserMathAttempts','user-1',{take:10}]]);
  assert.throws(()=>loadProfileActivity(api,'user-1','audit'));
});
test('draft retains independent edited fields and drops reverted values',()=>{
  const first=updateProfileDraft({},baseline,{firstName:'Пётр'});
  const second=updateProfileDraft(first,baseline,{email:'test@example.test'});
  assert.deepEqual(first,{firstName:'Пётр'}); assert.deepEqual(second,{firstName:'Пётр',email:'test@example.test'});
  assert.deepEqual(updateProfileDraft(second,baseline,{firstName:'Иван'}),{email:'test@example.test'});
  assert.deepEqual(updateProfileDraft({},baseline,{login:'sample',role:'Editor'}),{});
});
test('draft overlays canonical profile without replacing newly fetched untouched fields',()=>{
  const draft=updateProfileDraft({},baseline,{firstName:'Пётр'});
  const newer=profileForm({...baseline,email:'new@example.test',bio:'updated'});
  assert.deepEqual({...newer,...draft},{...newer,firstName:'Пётр'});
});
test('profile update payload excludes read-only and unauthorized metadata',()=>{
  const draft=updateProfileDraft({},baseline,{id:'different',assignedFeatureRoles:['SuperAdmin'],blocked:false,firstName:'Пётр'});
  assert.deepEqual(draft,{firstName:'Пётр'});
  assert.deepEqual(profilePayload({...baseline,...draft,assignedFeatureRoles:['SuperAdmin'],blocked:false,id:'different'}),{
    login:'sample', email:'', firstName:'Пётр', lastName:'', phoneNumber:'', profilePictureUrl:'', bio:'existing', role:'Editor',accountType:'human',
  });
});

test('clearing phone and avatar sends empty strings, not null ignored by Identity', () => {
  const old = profileForm({login:'sample',phoneNumber:'123',profilePictureUrl:'https://example.test/a.png'});
  const draft = updateProfileDraft({},old,{phoneNumber:'',profilePictureUrl:''});
  const payload = profilePayload({...old,...draft});
  assert.equal(payload.phoneNumber,''); assert.equal(payload.profilePictureUrl,'');
});
