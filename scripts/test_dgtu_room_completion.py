import copy
import unittest

from dgtu_archive_enrichment import source_id
from dgtu_room_completion import make_plan, summarize

def room(id,label,**overrides):
    return {'id':id,'name':label,'sourceIds':[source_id(label)],'capacity':None,'roomType':None,
            'equipmentKnown':False,'equipmentIds':[],**overrides}

class RoomCompletionTest(unittest.TestCase):
    def test_fill_only_unknown_and_distinguish_room_usage(self):
        evidence={'1-1':{'use':'lecture','computerDays':0},'1-2':{'use':'laboratory','computerDays':3},
                  '1-3':{'use':'practical','computerDays':0},'1-4':{'use':'sport','computerDays':0},
                  '1-5':{'use':'mixed','computerDays':4},'1-7':{'use':'laboratory','computerDays':10}}
        catalog={'rooms':[room(10,'1-1'),room(11,'1-2',equipmentIds=[9]),room(12,'1-3'),
                          room(13,'1-4'),room(14,'1-5',capacity=24),room(15,'1-6'),
                          room(16,'1-7',roomType='Лекционная',capacity=80,equipmentKnown=True,equipmentIds=[]),
                          room(17,'1-424')],
                 'equipment':[{'id':3,'name':'пк'},{'id':9,'name':'Проектор'}]}
        before=copy.deepcopy(catalog)
        result=make_plan(evidence,catalog)
        self.assertEqual(catalog,before)
        self.assertEqual(result['counts']['allRooms'],8)
        out={x['id']:x['after'] for x in result['allRooms']}
        self.assertEqual(out[10],{'capacity':110,'roomType':'Лекционная','equipmentKnown':False,'equipmentIds':[]})
        self.assertEqual(out[11],{'capacity':35,'roomType':'Лаборатория','equipmentKnown':True,'equipmentIds':[3,9]})
        for i in (12,13,15): self.assertIsNone(out[i]['capacity'])
        self.assertEqual(out[12]['roomType'],'Практическая')
        self.assertEqual(out[13]['roomType'],'Спортивная')
        self.assertIsNone(out[15]['roomType'])
        self.assertEqual(out[14],{'capacity':24,'roomType':'Компьютерная','equipmentKnown':True,'equipmentIds':[3]})
        self.assertEqual(out[16],{'capacity':80,'roomType':'Лекционная','equipmentKnown':True,'equipmentIds':[]})
        self.assertEqual(out[17],{'capacity':35,'roomType':'Компьютерная','equipmentKnown':True,'equipmentIds':[3]})

    def test_no_ambiguous_or_unbound_records_changed(self):
        catalog={'rooms':[room(1,'1-8а'),room(2,'1-8А'),room(3,'1-9',sourceIds=[])],
                 'equipment':[{'id':3,'name':'пк'}]}
        evidence={r['name']:{'use':'lecture','computerDays':0} for r in catalog['rooms']}
        self.assertEqual(make_plan(evidence,catalog)['counts']['details']['not_exactly_bound_or_ambiguous'],3)
        self.assertEqual(make_plan(evidence,catalog)['changes'],[])
        catalog['equipment'].append({'id':4,'name':' ПК '})
        with self.assertRaises(ValueError): make_plan(evidence,catalog)

    def test_classification_requires_three_distinct_dates(self):
        by_room={'1-1':{('2026-10-12',f'{i}:00',f'{i}:40','Лекция','X'):('lecture',False) for i in range(10)},
                 '1-2':{(f'2026-10-{i:02d}','10:00','10:40','Лекция','X'):('lecture',False) for i in range(3,8)}}
        self.assertEqual(summarize(by_room)['1-1']['use'],'unknown')
        self.assertEqual(summarize(by_room)['1-2']['use'],'lecture')

if __name__=='__main__':unittest.main()
