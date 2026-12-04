Feature: Data strictness
    Validate that the API meets data strictness / laxity requirements.

        Background:
            Given the SIS Vendor is authorized with namespacePrefixes "uri://ed-fi.org"
            Given the system has these descriptors
                  | descriptorValue                                                 |
                  | uri://ed-fi.org/GradeLevelDescriptor#Ninth grade                |
                  | uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School  |
                  | uri://ed-fi.org/GradeLevelDescriptor#Twelfth grade              |
                  | uri://ed-fi.org/AcademicSubjectDescriptor#English Language Arts |
            Given the system has these "schools"
                  | schoolId  | nameOfInstitution        | gradeLevels                                                                      | educationOrganizationCategories                                                                                   |
                  | 255901044 | Grand Bend Middle School | [ {"gradeLevelDescriptor": "uri://ed-fi.org/GradeLevelDescriptor#Ninth grade"} ] | [ {"educationOrganizationCategoryDescriptor": "uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School"} ] |

        @API-236
        @e2e-ci-shard-4
        Scenario: 04 Ensure clients can create a resource using numeric 0 for booleans
             When a POST request is made to "/ed-fi/classPeriods" with
                  """
                  {
                      "classPeriodName": "Class Period Numeric 0",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": 0
                  }
                  """
             Then it should respond with 201
              And the record can be retrieved with a GET request
                  """
                       {
                           "id": "{id}",
                           "classPeriodName": "Class Period Numeric 0",
                           "schoolReference": {
                               "schoolId": 255901044
                           },
                           "officialAttendancePeriod": false
                       }
                  """

        @API-237
        @e2e-ci-shard-4
        Scenario: 05 Ensure clients can update a resource using numeric 1 for booleans
            Given a POST request is made to "/ed-fi/classPeriods" with
                  """
                  {
                      "classPeriodName": "Class Period Numeric 1",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": false
                  }
                  """
             When a PUT request is made to "/ed-fi/classPeriods/{id}" with
                  """
                  {
                      "id": "{id}",
                      "classPeriodName": "Class Period Numeric 1",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": 1
                  }
                  """
             Then it should respond with 204
              And the record can be retrieved with a GET request
                  """
                       {
                           "id": "{id}",
                           "classPeriodName": "Class Period Numeric 1",
                           "schoolReference": {
                               "schoolId": 255901044
                           },
                           "officialAttendancePeriod": true
                       }
                  """

        @API-238
        @e2e-ci-shard-4
        Scenario: 06 Ensure clients cannot create a resource using incorrect numeric values for booleans
             When a POST request is made to "/ed-fi/classPeriods" with
                  """
                  {
                      "classPeriodName": "Class Period Invalid Numeric 2",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": 2
                  }
                  """
             Then it should respond with 400
              And the response body is
                  """
                  {
                      "detail": "Data validation failed. See 'validationErrors' for details.",
                      "type": "urn:ed-fi:api:bad-request:data-validation-failed",
                      "title": "Data Validation Failed",
                      "status": 400,
                      "correlationId": null,
                      "validationErrors": {
                          "$.officialAttendancePeriod": [
                              "officialAttendancePeriod Value is \"integer\" but should be \"boolean\""
                          ]
                      },
                      "errors": []
                  }
                  """

        @API-239
        @e2e-ci-shard-4
        Scenario: 07 Ensure clients cannot create a resource using incorrect numeric string values for booleans
             When a POST request is made to "/ed-fi/classPeriods" with
                  """
                  {
                      "classPeriodName": "Class Period Invalid Numeric String 2",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": "2"
                  }
                  """
             Then it should respond with 400
              And the response body is
                  """
                  {
                      "detail": "Data validation failed. See 'validationErrors' for details.",
                      "type": "urn:ed-fi:api:bad-request:data-validation-failed",
                      "title": "Data Validation Failed",
                      "status": 400,
                      "correlationId": null,
                      "validationErrors": {
                          "$.officialAttendancePeriod": [
                              "officialAttendancePeriod Value is \"string\" but should be \"boolean\""
                          ]
                      },
                      "errors": []
                  }
                  """

        @API-240
        @e2e-ci-shard-4
        Scenario: 08 Ensure clients can create a resource using expected booleans
             When a POST request is made to "/ed-fi/classPeriods" with
                  """
                  {
                      "classPeriodName": "Class Period Test 2",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": true
                  }
                  """
             Then it should respond with 201

        @API-241
        @e2e-ci-shard-4
        Scenario: 09 Ensure clients can update a resource using expected booleans
            Given a POST request is made to "/ed-fi/classPeriods" with
                  """
                  {
                      "classPeriodName": "Class Period Test 2",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": true
                  }
                  """
             When a PUT request is made to "/ed-fi/classPeriods/{id}" with
                  """
                  {
                      "id": "{id}",
                      "classPeriodName": "Class Period Test 2",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": false
                  }
                  """
             Then it should respond with 204

        @API-242
        @e2e-ci-shard-4
        Scenario: 10 Ensure clients can create a resource using expected booleans as string
             When a POST request is made to "/ed-fi/classPeriods" with
                  """
                  {
                      "classPeriodName": "Class Period Test 3",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": "true"
                  }
                  """
             Then it should respond with 201
              And the record can be retrieved with a GET request
                  """
                       {
                           "id": "{id}",
                           "classPeriodName": "Class Period Test 3",
                           "schoolReference": {
                               "schoolId": 255901044
                           },
                           "officialAttendancePeriod": true
                       }
                  """

        @API-243
        @e2e-ci-shard-4
        Scenario: 11 Ensure clients can update a resource using expected booleans as strings
            Given a POST request is made to "/ed-fi/classPeriods" with
                  """
                  {
                      "classPeriodName": "Class Period Test 3",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": true
                  }
                  """
             When a PUT request is made to "/ed-fi/classPeriods/{id}" with
                  """
                  {
                      "id": "{id}",
                      "classPeriodName": "Class Period Test 3",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": "false"
                  }
                  """
             Then it should respond with 204
              And the record can be retrieved with a GET request
                  """
                       {
                           "id": "{id}",
                           "classPeriodName": "Class Period Test 3",
                           "schoolReference": {
                               "schoolId": 255901044
                           },
                           "officialAttendancePeriod": false
                       }
                  """

        @API-244
        @e2e-ci-shard-4
        Scenario: 12 Ensure clients can create a resource using numeric string 1 for booleans
             When a POST request is made to "/ed-fi/classPeriods" with
                  """
                  {
                      "classPeriodName": "Class Period Numeric String 1",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": "1"
                  }
                  """
             Then it should respond with 201
              And the record can be retrieved with a GET request
                  """
                       {
                           "id": "{id}",
                           "classPeriodName": "Class Period Numeric String 1",
                           "schoolReference": {
                               "schoolId": 255901044
                           },
                           "officialAttendancePeriod": true
                       }
                  """

        @API-245
        @e2e-ci-shard-4
        Scenario: 13 Ensure clients can update a resource using numeric string 0 for booleans
            Given a POST request is made to "/ed-fi/classPeriods" with
                  """
                  {
                      "classPeriodName": "Class Period Numeric String 0",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": true
                  }
                  """
             When a PUT request is made to "/ed-fi/classPeriods/{id}" with
                  """
                  {
                      "id": "{id}",
                      "classPeriodName": "Class Period Numeric String 0",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": "0"
                  }
                  """
             Then it should respond with 204
              And the record can be retrieved with a GET request
                  """
                       {
                           "id": "{id}",
                           "classPeriodName": "Class Period Numeric String 0",
                           "schoolReference": {
                               "schoolId": 255901044
                           },
                           "officialAttendancePeriod": false
                       }
                  """

        @API-246
        @e2e-ci-shard-4
        Scenario: 14 Ensure clients cannot update a resource that is using a different value type than boolean
            Given a POST request is made to "/ed-fi/classPeriods" with
                  """
                  {
                      "classPeriodName": "Class Period Test 4",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": true
                  }
                  """
             When a PUT request is made to "/ed-fi/classPeriods/{id}" with
                  """
                  {
                      "id": "{id}",
                      "classPeriodName": "Class Period Test 4",
                      "schoolReference": {
                          "schoolId": 255901044
                      },
                      "officialAttendancePeriod": "string"
                  }
                  """
             Then it should respond with 400
              And the response body is
                  """
                  {
                      "detail": "Data validation failed. See 'validationErrors' for details.",
                      "type": "urn:ed-fi:api:bad-request:data-validation-failed",
                      "title": "Data Validation Failed",
                      "status": 400,
                      "correlationId": null,
                      "validationErrors": {
                          "$.officialAttendancePeriod": [
                              "officialAttendancePeriod Value is \"string\" but should be \"boolean\""
                          ]
                      },
                      "errors": []
                  }
                  """


        @API-248
        @e2e-ci-shard-4
        Scenario: 16 Create a school with mixed-case property names and retrieve it with schema spelling
             When a POST request is made to "/ed-fi/schools" with
                  """
                  {
                      "schoolId": 1732016,
                      "nameOfInstitution": "North High School",
                      "SHORTNAMEOFINSTITUTION": "North High",
                      "educationOrganizationCategories": [
                          { "educationOrganizationCategoryDescriptor": "uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School" }
                      ],
                      "GRADELEVELS": [
                          { "GradeLevelDescriptor": "uri://ed-fi.org/GradeLevelDescriptor#Ninth grade" }
                      ]
                  }
                  """
             Then it should respond with 201
              And the record can be retrieved with a GET request
                  """
                  {
                      "id": "{id}",
                      "schoolId": 1732016,
                      "nameOfInstitution": "North High School",
                      "shortNameOfInstitution": "North High",
                      "educationOrganizationCategories": [
                          { "educationOrganizationCategoryDescriptor": "uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School" }
                      ],
                      "gradeLevels": [
                          { "gradeLevelDescriptor": "uri://ed-fi.org/GradeLevelDescriptor#Ninth grade" }
                      ]
                  }
                  """
              And the response body should not contain fields "GRADELEVELS, SHORTNAMEOFINSTITUTION"
              And the response body should not contain path "gradeLevels.0.GradeLevelDescriptor"

        @API-249
        @e2e-ci-shard-4
        Scenario: 17 Update a school with mixed-case property names and retrieve it with schema spelling
            Given a POST request is made to "/ed-fi/schools" with
                  """
                  {
                      "schoolId": 1732017,
                      "nameOfInstitution": "South High School",
                      "shortNameOfInstitution": "South HS",
                      "educationOrganizationCategories": [
                          { "educationOrganizationCategoryDescriptor": "uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School" }
                      ],
                      "gradeLevels": [
                          { "gradeLevelDescriptor": "uri://ed-fi.org/GradeLevelDescriptor#Ninth grade" }
                      ]
                  }
                  """
             Then it should respond with 201
             When a PUT request is made to "/ed-fi/schools/{id}" with
                  """
                  {
                      "id": "{id}",
                      "schoolId": 1732017,
                      "nameOfInstitution": "South High School",
                      "SHORTNAMEOFINSTITUTION": "South High",
                      "educationOrganizationCategories": [
                          { "educationOrganizationCategoryDescriptor": "uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School" }
                      ],
                      "GRADELEVELS": [
                          { "GradeLevelDescriptor": "uri://ed-fi.org/GradeLevelDescriptor#Twelfth grade" }
                      ]
                  }
                  """
             Then it should respond with 204
              And the record can be retrieved with a GET request
                  """
                  {
                      "id": "{id}",
                      "schoolId": 1732017,
                      "nameOfInstitution": "South High School",
                      "shortNameOfInstitution": "South High",
                      "educationOrganizationCategories": [
                          { "educationOrganizationCategoryDescriptor": "uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School" }
                      ],
                      "gradeLevels": [
                          { "gradeLevelDescriptor": "uri://ed-fi.org/GradeLevelDescriptor#Twelfth grade" }
                      ]
                  }
                  """
              And the response body should not contain fields "GRADELEVELS, SHORTNAMEOFINSTITUTION"
              And the response body should not contain path "gradeLevels.0.GradeLevelDescriptor"

        @API-255
        @e2e-ci-shard-4
        Scenario: 18 Accept missing time in a POST request with a datetime property
            Given a POST request is made to "/ed-fi/assessments" with
                  """
                  {
                      "assessmentIdentifier": "01774fa3-06f1-47fe-8801-c8b1e65057f2",
                      "namespace": "uri://ed-fi.org/Assessment/Assessment.xml", "academicSubjects": [
                          {
                              "academicSubjectDescriptor": "uri://ed-fi.org/AcademicSubjectDescriptor#English Language Arts"
                          }
                      ],
                      "assessmentTitle": "title"
                  }
                  """
            Given a POST request is made to "/ed-fi/schoolYearTypes" with
                  """
                  {
                    "schoolYear": 2022,
                    "schoolYearDescription": "2022",
                    "currentSchoolYear": true
                  }
                  """
            Given a POST request is made to "/ed-fi/students" with
                  """
                  {
                    "studentUniqueId": "604906",
                    "firstName": "first",
                    "lastSurname": "last",
                    "birthDate": "2001-01-01"
                  }
                  """
             When a POST request is made to "/ed-fi/studentAssessments" with
                # Adminstration Date is missing the time - THIS IS ACCEPTED BY THE ODS/API
                  """
                  {
                      "assessmentReference": {
                          "assessmentIdentifier": "01774fa3-06f1-47fe-8801-c8b1e65057f2",
                          "namespace": "uri://ed-fi.org/Assessment/Assessment.xml"
                      },
                      "schoolYearTypeReference": {
                          "schoolYear": 2022
                      },
                      "studentReference": {
                          "studentUniqueId": "604906"
                      },
                      "studentAssessmentIdentifier": "/Qhqqe/gI4p3RguP68ZEDArGHM64FKnCg/RLHG8c",
                      "administrationDate": "2021-09-28"
                  }
                  """
             Then it should respond with 201
              And the record can be retrieved with a GET request
                  """
                  {
                      "id": "{id}",
                      "assessmentReference": {
                          "assessmentIdentifier": "01774fa3-06f1-47fe-8801-c8b1e65057f2",
                          "namespace": "uri://ed-fi.org/Assessment/Assessment.xml"
                      },
                      "schoolYearTypeReference": {
                          "schoolYear": 2022
                      },
                      "studentReference": {
                          "studentUniqueId": "604906"
                      },
                      "studentAssessmentIdentifier": "/Qhqqe/gI4p3RguP68ZEDArGHM64FKnCg/RLHG8c",
                      "administrationDate": "2021-09-28T00:00:00Z"
                  }
                  """

        @e2e-ci-shard-4
        Scenario: 19 Accept missing time in a POST request with a datetime property with slashes
            Given a POST request is made to "/ed-fi/assessments" with
                  """
                  {
                      "assessmentIdentifier": "01774fa3-06f1-47fe-8801-c8b1e65057f2",
                      "namespace": "uri://ed-fi.org/Assessment/Assessment.xml", "academicSubjects": [
                          {
                              "academicSubjectDescriptor": "uri://ed-fi.org/AcademicSubjectDescriptor#English Language Arts"
                          }
                      ],
                      "assessmentTitle": "title"
                  }
                  """
            Given a POST request is made to "/ed-fi/schoolYearTypes" with
                  """
                  {
                    "schoolYear": 2022,
                    "schoolYearDescription": "2022",
                    "currentSchoolYear": true
                  }
                  """
            Given a POST request is made to "/ed-fi/students" with
                  """
                  {
                    "studentUniqueId": "604906",
                    "firstName": "first",
                    "lastSurname": "last",
                    "birthDate": "2001-01-01"
                  }
                  """
             When a POST request is made to "/ed-fi/studentAssessments" with
                # Adminstration Date has slashes - THIS IS ACCEPTED BY THE ODS/API
                  """
                  {
                      "assessmentReference": {
                          "assessmentIdentifier": "01774fa3-06f1-47fe-8801-c8b1e65057f2",
                          "namespace": "uri://ed-fi.org/Assessment/Assessment.xml"
                      },
                      "schoolYearTypeReference": {
                          "schoolYear": 2022
                      },
                      "studentReference": {
                          "studentUniqueId": "604906"
                      },
                      "studentAssessmentIdentifier": "/Qhqqe/gI4p3RguP68ZEDArGHM64FKnCg/RLHG8c",
                      "administrationDate": "2021/09/28"
                  }
                  """
             Then it should respond with 200
              And the record can be retrieved with a GET request
                  """
                  {
                      "id": "{id}",
                      "assessmentReference": {
                          "assessmentIdentifier": "01774fa3-06f1-47fe-8801-c8b1e65057f2",
                          "namespace": "uri://ed-fi.org/Assessment/Assessment.xml"
                      },
                      "schoolYearTypeReference": {
                          "schoolYear": 2022
                      },
                      "studentReference": {
                          "studentUniqueId": "604906"
                      },
                      "studentAssessmentIdentifier": "/Qhqqe/gI4p3RguP68ZEDArGHM64FKnCg/RLHG8c",
                      "administrationDate": "2021-09-28T00:00:00Z"
                  }
                  """

        @e2e-ci-shard-4
        Scenario: 20 Accept time with AM PM And Convert To UTC ISO8601 in a POST request
            Given a POST request is made to "/ed-fi/assessments" with
                  """
                  {
                      "assessmentIdentifier": "01774fa3-06f1-47fe-8801-c8b1e65057f5",
                      "namespace": "uri://ed-fi.org/Assessment/Assessment.xml", "academicSubjects": [
                          {
                              "academicSubjectDescriptor": "uri://ed-fi.org/AcademicSubjectDescriptor#English Language Arts"
                          }
                      ],
                      "assessmentTitle": "title"
                  }
                  """
            Given a POST request is made to "/ed-fi/schoolYearTypes" with
                  """
                  {
                    "schoolYear": 2022,
                    "schoolYearDescription": "2022",
                    "currentSchoolYear": true
                  }
                  """
            Given a POST request is made to "/ed-fi/students" with
                  """
                  {
                    "studentUniqueId": "604906",
                    "firstName": "first",
                    "lastSurname": "last",
                    "birthDate": "2001-01-01"
                  }
                  """
             When a POST request is made to "/ed-fi/studentAssessments" with
                # Adminstration Date is missing the time - THIS IS ACCEPTED BY THE ODS/API
                  """
                  {
                      "assessmentReference": {
                          "assessmentIdentifier": "01774fa3-06f1-47fe-8801-c8b1e65057f5",
                          "namespace": "uri://ed-fi.org/Assessment/Assessment.xml"
                      },
                      "schoolYearTypeReference": {
                          "schoolYear": 2022
                      },
                      "studentReference": {
                          "studentUniqueId": "604906"
                      },
                      "studentAssessmentIdentifier": "/Qhqqe/gI4p3RguP68ZEDArGHM64FKnCg/RLHG8j",
                      "administrationDate": "2021-09-28 2:15:30 PM"
                  }
                  """
             Then it should respond with 201
              And the record can be retrieved with a GET request
                  """
                  {
                      "id": "{id}",
                      "assessmentReference": {
                          "assessmentIdentifier": "01774fa3-06f1-47fe-8801-c8b1e65057f5",
                          "namespace": "uri://ed-fi.org/Assessment/Assessment.xml"
                      },
                      "schoolYearTypeReference": {
                          "schoolYear": 2022
                      },
                      "studentReference": {
                          "studentUniqueId": "604906"
                      },
                      "studentAssessmentIdentifier": "/Qhqqe/gI4p3RguP68ZEDArGHM64FKnCg/RLHG8j",
                      "administrationDate": "2021-09-28T14:15:30Z"
                  }
                  """

        @e2e-ci-shard-4
        Scenario: 21 accept time without zone and it will be added automatically
            Given a POST request is made to "/ed-fi/assessments" with
                  """
                  {
                      "assessmentIdentifier": "01774fa3-06f1-47fe-8801-c8b1e65057f8",
                      "namespace": "uri://ed-fi.org/Assessment/Assessment.xml", "academicSubjects": [
                          {
                              "academicSubjectDescriptor": "uri://ed-fi.org/AcademicSubjectDescriptor#English Language Arts"
                          }
                      ],
                      "assessmentTitle": "title"
                  }
                  """
            Given a POST request is made to "/ed-fi/schoolYearTypes" with
                  """
                  {
                    "schoolYear": 2022,
                    "schoolYearDescription": "2022",
                    "currentSchoolYear": true
                  }
                  """
            Given a POST request is made to "/ed-fi/students" with
                  """
                  {
                    "studentUniqueId": "604906",
                    "firstName": "first",
                    "lastSurname": "last",
                    "birthDate": "2001-01-01"
                  }
                  """
             When a POST request is made to "/ed-fi/studentAssessments" with
                # Adminstration Date is missing the time - THIS IS ACCEPTED BY THE ODS/API
                  """
                  {
                      "assessmentReference": {
                          "assessmentIdentifier": "01774fa3-06f1-47fe-8801-c8b1e65057f8",
                          "namespace": "uri://ed-fi.org/Assessment/Assessment.xml"
                      },
                      "schoolYearTypeReference": {
                          "schoolYear": 2022
                      },
                      "studentReference": {
                          "studentUniqueId": "604906"
                      },
                      "studentAssessmentIdentifier": "/Qhqqe/gI4p3RguP68ZEDArGHM64FKnCg/RLHG8k",
                      "administrationDate": "2022-09-05T16:44:33"
                  }
                  """
             Then it should respond with 201
              And the record can be retrieved with a GET request
                  """
                  {
                      "id": "{id}",
                      "assessmentReference": {
                          "assessmentIdentifier": "01774fa3-06f1-47fe-8801-c8b1e65057f8",
                          "namespace": "uri://ed-fi.org/Assessment/Assessment.xml"
                      },
                      "schoolYearTypeReference": {
                          "schoolYear": 2022
                      },
                      "studentReference": {
                          "studentUniqueId": "604906"
                      },
                      "studentAssessmentIdentifier": "/Qhqqe/gI4p3RguP68ZEDArGHM64FKnCg/RLHG8k",
                      "administrationDate": "2022-09-05T16:44:33Z"
                  }
                  """
