import copy
import unittest

from dgtu_room_specialties import plan, specialty


class RoomSpecialtyTests(unittest.TestCase):
    def test_only_exact_formats_and_no_mediate_lookup_for_lecture(self):
        for subject,kind,key in (
            ('лаб химия','laboratory','chemistry'),('лаб квантовая физика','laboratory','physics'),
            ('пр электротехника','practical','electronics'),('пр программирование','practical','it'),
            ('пр физическая культура','sport','sport'),('лаб материаловедение','laboratory','materials'),
            ('лек химия','lecture',None),('лабораторная на удаленке',None,None),
        ):
            self.assertEqual(specialty(subject,kind),key)

    def test_phase2_preserves_manual_room_and_assigns_all_types(self):
        def row(i,label,capacity=None,type_=None,equipment=None,known=False,decision='untouched',manual=None):
            state={'capacity':capacity,'roomType':type_,'equipmentKnown':known,'equipmentIds':equipment or []}
            return {'id':i,'name':label,'before':manual or state,'after':state,'decision':decision}
        phase1={'targetUrl':'http://127.0.0.1:18080','publicVersion':{},'allRooms':[
            row(1,'1-398',30,'Лаборатория',[3],True),
            row(2,'1-399',None,'Смешанная',manual={'capacity':None,'roomType':None,'equipmentKnown':False,'equipmentIds':[]}),
            row(3,'1-400',None,None,decision='not_exactly_bound_or_ambiguous'),
            row(4,'1-401',110,'Лекционная',manual={'capacity':None,'roomType':None,'equipmentKnown':False,'equipmentIds':[]}),
        ]}
        prev=copy.deepcopy(phase1)
        result=plan(phase1,{'1-398':{'physics':{'labDays':9,'days':10,'distinctMeetings':10}},
                            '1-399':{'chemistry':{'labDays':4,'days':4,'distinctMeetings':4}},
                            '1-400':{'electronics':{'labDays':4,'days':4,'distinctMeetings':4}}})
        self.assertEqual(phase1,prev)
        rows={r['id']:r for r in result['allRooms']}
        self.assertEqual(rows[1]['before'],rows[1]['after'])
        self.assertEqual(rows[1]['equipmentNamesToAdd'],[])
        self.assertEqual(rows[2]['after']['roomType'],'Лаборатория')
        self.assertEqual(rows[2]['after']['capacity'],35)
        self.assertEqual(rows[2]['equipmentNamesToAdd'],['Химическое оборудование'])
        self.assertEqual(rows[3]['after']['roomType'],'Универсальная')
        self.assertEqual(rows[3]['equipmentNamesToAdd'],['Базовое оснащение'])
        self.assertEqual(rows[4]['after']['capacity'],110)
        self.assertTrue(all(x['after']['equipmentKnown'] for x in rows.values()))


if __name__=='__main__':unittest.main()
