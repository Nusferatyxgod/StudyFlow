"""Проверка происхождения характеристик, прав и сохранности при обычном CRUD."""
import json
import os
import uuid
import urllib.request
import urllib.error

base = os.environ.get('STUDYFLOW_URL', 'http://localhost:8080')
def call(method, path, body=None, token=None, expected=200):
    headers={'Content-Type':'application/json'}
    if token: headers['Authorization']='Bearer '+token
    data=None if body is None else json.dumps(body).encode()
    try:
        with urllib.request.urlopen(urllib.request.Request(base+path,data,headers,method=method),timeout=30) as response: status,content=response.status,response.read()
    except urllib.error.HTTPError as error: status,content=error.code,error.read()
    assert status==expected,(path,status,content[:500])
    return json.loads(content) if content else None

dispatcher=call('POST','/api/auth/login',{'login':'dispatcher','password':os.environ['DISPATCHER_PASSWORD']})['token']
student=call('POST','/api/auth/login',{'login':'student','password':os.environ['STUDENT_PASSWORD']})['token']
public=call('GET','/api/public/version')
room=call('POST','/api/catalog/rooms',{'name':'Проверка происхождения '+uuid.uuid4().hex,'capacity':30,'roomType':'Компьютерная'},dispatcher,201)
path='/api/catalog/rooms/'+str(room['id'])
value={'status':'test','reason':'Фиксированный тестовый профиль, не сведения ДГТУ.','fields':['capacity','computerCount'],'computerCount':30}
call('PUT',path+'/characteristics',value,student,403)
call('PUT',path+'/characteristics',{**value,'status':'invented'},dispatcher,400)
call('PUT',path+'/characteristics',{**value,'computerCount':-1},dispatcher,400)
call('PUT',path+'/characteristics',{**value,'fields':['password']},dispatcher,400)
value['evidence']=[{'field':'equipmentIds','value':'Проектор','sourceUrl':'https://donstu.ru/sveden/objects/','checkedOn':'2026-10-04'}]
call('PUT',path+'/characteristics',{**value,'evidence':[{**value['evidence'][0],'sourceUrl':'javascript:alert(1)'}]},dispatcher,400)
call('PUT',path+'/characteristics',{**value,'evidence':[{**value['evidence'][0],'checkedOn':'2026-99-99'}]},dispatcher,400)
call('PUT',path+'/characteristics',value,dispatcher)
call('PUT',path,{**room,'capacity':25},dispatcher)
call('GET','/api/catalog/rooms',token=student,expected=403)
saved=next(e for e in call('GET','/api/catalog/rooms',token=dispatcher) if e['id']==room['id'])
assert saved['characteristics']['status']=='test' and saved['capacity']==25 and saved['characteristics']['evidence']==value['evidence']
call('DELETE',path,token=dispatcher,expected=204)
assert all(e['id']!=room['id'] for e in call('GET','/api/catalog/rooms',token=dispatcher))
assert public==call('GET','/api/public/version')
print('Характеристики: права, валидация, происхождение при CRUD и сохранность публикации проверены.')
