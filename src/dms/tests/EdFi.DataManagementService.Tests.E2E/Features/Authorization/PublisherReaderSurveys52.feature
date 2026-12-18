@DMS1677 @DMS1677Ds52 @e2e-ci-shard-3 @MssqlRepresentative @reset-data-before-scenario
Feature: The shipped API Publisher Reader inherits namespace-authorized survey reads on DS 5.2 and cannot write them

    The DS 5.2 hierarchy already grants the shipped EdFiAPIPublisherReader claim set the survey domain by
    inheritance; this feature proves it unchanged. The six core survey routes and the two TPDM person-target
    association routes are used. DS 5.2 has no survey section aggregate response, so this fixture does
    not need the TPDM evaluation chain.
    Fixture rows are written through the API by the shipped SeedLoader and EdFiSandbox claim sets in an
    authorized namespace (uri://ed-fi.org/DMS1677/Allowed) and an excluded one (uri://ns2.org/DMS1677/Denied).

    Background:
        Given the DMS 1677 survey writers and the shipped Publisher Reader are provisioned
          And the DMS 1677 survey change version floor is captured
          And the DMS 1677 survey graph for standard "5.2" exists in the allowed and denied namespaces
         When the shipped Publisher Reader claim set metadata is read and DMS reloads its claim sets

    Scenario Outline: E01 Reader reads the allowed namespace of <route> and the CMS metadata grants only Read and ReadChanges
        Then the metadata grants claim "<claim>" only Read and ReadChanges, each NamespaceBased
         And the Reader collection of "<route>" contains the allowed row and excludes the denied row
         And the Reader reads the allowed row of "<route>" by id with 200
        Examples:
                | route | claim |
                | ed-fi/surveys | http://ed-fi.org/identity/claims/ed-fi/survey |
                | ed-fi/surveyQuestions | http://ed-fi.org/identity/claims/ed-fi/surveyQuestion |
                | ed-fi/surveyQuestionResponses | http://ed-fi.org/identity/claims/ed-fi/surveyQuestionResponse |
                | ed-fi/surveyResponses | http://ed-fi.org/identity/claims/ed-fi/surveyResponse |
                | ed-fi/surveySections | http://ed-fi.org/identity/claims/ed-fi/surveySection |
                | ed-fi/surveySectionResponses | http://ed-fi.org/identity/claims/ed-fi/surveySectionResponse |
                | tpdm/surveyResponsePersonTargetAssociations | http://ed-fi.org/identity/claims/tpdm/surveyResponsePersonTargetAssociation |
                | tpdm/surveySectionResponsePersonTargetAssociations | http://ed-fi.org/identity/claims/tpdm/surveySectionResponsePersonTargetAssociation |

    Scenario Outline: E02 Reader is denied the excluded namespace of <route> by id
        Then the Reader reading the denied row of "<route>" by id gets 403
         And the Reader collection of "<route>" contains the allowed row and excludes the denied row
        Examples:
                | route |
                | ed-fi/surveys |
                | ed-fi/surveyQuestions |
                | ed-fi/surveyQuestionResponses |
                | ed-fi/surveyResponses |
                | ed-fi/surveySections |
                | ed-fi/surveySectionResponses |
                | tpdm/surveyResponsePersonTargetAssociations |
                | tpdm/surveySectionResponsePersonTargetAssociations |

    Scenario Outline: E03 Reader change-version window of <route> contains the allowed row and excludes the denied row
        Then the Reader change window of "<route>" contains the allowed row and excludes the denied row
        Examples:
                | route |
                | ed-fi/surveys |
                | ed-fi/surveyQuestions |
                | ed-fi/surveyQuestionResponses |
                | ed-fi/surveyResponses |
                | ed-fi/surveySections |
                | ed-fi/surveySectionResponses |

    Scenario Outline: E04 Reader cannot POST, PUT or DELETE <route>
        Then the Reader cannot POST a valid new "<route>" row and the writer sees no such row
         And the Reader cannot PUT a valid update of the "<route>" row and the writer state is unchanged
         And the Reader cannot DELETE the "<route>" row and the writer can still read it
        Examples:
                | route |
                | ed-fi/surveys |
                | ed-fi/surveyQuestions |
                | ed-fi/surveyQuestionResponses |
                | ed-fi/surveyResponses |
                | ed-fi/surveySections |
                | ed-fi/surveySectionResponses |
                | tpdm/surveyResponsePersonTargetAssociations |
                | tpdm/surveySectionResponsePersonTargetAssociations |

    # TPDM dependents are deleted first by the shared dependency-ordered step.
    Scenario Outline: E05 Reader deletes window of <route> lists exactly the allowed deleted rows
         When the writer deletes every survey row of both namespaces in dependency order
         Then the Reader deletes window of "<route>" lists exactly the allowed deleted rows

        Examples:
                | route |
                | ed-fi/surveys |
                | ed-fi/surveyQuestions |
                | ed-fi/surveyQuestionResponses |
                | ed-fi/surveyResponses |
                | ed-fi/surveySections |
                | ed-fi/surveySectionResponses |

    Scenario Outline: E07 Reader keyChanges window of <route> responds 200 and is empty
        Then the Reader keyChanges window of "<route>" responds 200 and is empty

        Examples:
                | route |
                | ed-fi/surveys |
                | ed-fi/surveyQuestions |
                | ed-fi/surveyQuestionResponses |
                | ed-fi/surveyResponses |
                | ed-fi/surveySections |
                | ed-fi/surveySectionResponses |
