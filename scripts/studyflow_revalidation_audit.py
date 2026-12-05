"""Verify stale catalogue data Cannot be committed through the normal scheduling workflow."""
import datetime as dt
import json
import uuid
import studyflow_reliability_audit as audit

def main():
    audit.BASE='http://127.0.0.1:58080'
    audit.PROJECT='studyflow-roomtype-qa'
    bindings = json.loads(audit.docker('inspect','--format','{{json .HostConfig.PortBindings}}',audit.PROJECT+'-web-1'))
    assert bindings['80/tcp']==[{'HostIp':'127.0.0.1','HostPort':'58080'}]
    audit.ready('public/version')
    token=audit.login('dispatcher')
    tag='Revalidation '+uuid.uuid4().hex[:8]
    def get(path): return audit.ok(path,token=token)
    def post(path,body,status=200): return audit.ok(path,'POST',body,token,status)
    def make(kind,data): return post('catalog/'+kind,data,201)['id']
    d='2099-12-14'
    subject=make('subjects',{'name':tag})
    teacher=make('teachers',{'name':tag,'subjectIds':[subject]})
    pupil=make('groups',{'name':tag,'studentCount':30})
    eq=make('equipment',{'name':tag})
    roomdata={'name':tag,'roomType':'Лаборатория','capacity':35,'equipmentKnown':True,'equipmentIds':[eq]}
    room=make('rooms',roomdata)
    cal=post('planning/calendars',{'version':0,'input':{'name':tag,'from':d,'to':d,'excludedDates':[],
            'slots':[{'weekday':dt.date.fromisoformat(d).isoweekday(),'startsAt':'09:00','endsAt':'10:35'}]}})['id']
    load=post('planning/workload',{'version':0,'input':{'kind':'Лабораторная','subjectId':subject,'teacherIds':[teacher],
            'participants':[{'groupId':pupil,'subgroup':0}],'from':d,'to':d,'durationMinutes':95,
            'lessonCount':1,'equipmentIds':[eq]}})['id']
    simulate={'calendarId':cal,'workloadIds':[load], 'allowComputerRoomFallback':True}
    preview=post('planning/workload-calculation/preview',simulate)
    assert len(preview['placed'])==1 and preview['placed'][0]['roomId']==room
    before=get('public/version')['revision']
    def room_update(**changes):return audit.ok('catalog/rooms/'+str(room),'PUT',dict(roomdata,**changes),token)
    def apply(calc): return 'planning/workload-calculation/'+calc['calculationId']+'/apply'

    room_update(equipmentIds=[])
    audit.ok(apply(preview),'POST',token=token,status=409)
    assert not post('planning/workload-calculation/preview',simulate)['placed']
    audit.passed('Loss of required equipment invalidates both preview and saving')
    room_update(capacity=29)
    audit.ok(apply(preview),'POST',token=token,status=409)
    assert not post('planning/workload-calculation/preview',simulate)['placed']
    audit.passed('Shrinking from 35 to 29 blocks a 30-person group on save and recalculation')
    room_update()
    unrelated={'version':0,'input':{'kind':'teachers','resourceId':teacher,'date':d,'startsAt':'09:00','endsAt':'10:35','reason':tag}}
    block=post('planning/unavailability',unrelated)['id']
    audit.ok(apply(preview),'POST',token=token,status=409)
    assert not post('planning/workload-calculation/preview',simulate)['placed']
    audit.ok(f'planning/unavailability/{block}?version=1','DELETE',token=token,status=204)
    audit.passed('Teacher unavailability added after preview blocks both operations')
    fresh=post('planning/workload-calculation/preview',simulate)
    result=audit.ok(apply(fresh),'POST',token=token)
    code,_=audit.port(apply(fresh),'POST',token=token)
    assert code==409,code
    assert get('public/version')['revision']==before
    list_=get('planning/generated-drafts')
    assert sum(1 for draft in list_ if any(x['workloadId']==load for x in draft['lessons']))==1
    audit.passed('Recalculation after correction works, duplicate save is blocked and no publication occurs')
    audit.ok('auth/logout','POST',token=token,status=204)

if __name__=='__main__':main()
