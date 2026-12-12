@DMS1677 @StandardVersion-6_1 @reset-data-before-scenario
Feature: The shipped API Publisher Reader reads the DS 6.1 survey domain by namespace and cannot write it

    The shipped EdFiAPIPublisherReader claim set is used exactly as shipped. Every fixture row is written
    through the API by the shipped SeedLoader and EdFiSandbox claim sets in an authorized namespace
    (uri://ed-fi.org/DMS1677/Allowed) and an excluded one (uri://ns2.org/DMS1677/Denied); the Reader's
    vendor is authorized for the uri://ed-fi.org prefix only.

    Background:
        Given the DMS 1677 survey writers and the shipped Publisher Reader are provisioned
          And the DMS 1677 survey change version floor is captured
          And the DMS 1677 survey graph for standard "6.1" exists in the allowed and denied namespaces
         When the shipped Publisher Reader claim set metadata is read and DMS reloads its claim sets

    # E01: CMS metadata grants exactly Read and ReadChanges, NamespaceBased; allowed rows are visible.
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
                | ed-fi/surveyResponsePersonTargetAssociations | http://ed-fi.org/identity/claims/ed-fi/surveyResponsePersonTargetAssociation |
                | ed-fi/surveySectionResponsePersonTargetAssociations | http://ed-fi.org/identity/claims/ed-fi/surveySectionResponsePersonTargetAssociation |
                | ed-fi/surveySectionAggregateResponses | http://ed-fi.org/identity/claims/ed-fi/surveySectionAggregateResponse |

    # E02: the excluded namespace is denied by id and absent from collections.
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
                | ed-fi/surveyResponsePersonTargetAssociations |
                | ed-fi/surveySectionResponsePersonTargetAssociations |
                | ed-fi/surveySectionAggregateResponses |

    # E03: the change-version window of the main resource admits the allowed row only.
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
                | ed-fi/surveyResponsePersonTargetAssociations |
                | ed-fi/surveySectionResponsePersonTargetAssociations |
                | ed-fi/surveySectionAggregateResponses |

    # E04: the Reader cannot create, update or delete; writer-visible state is unchanged.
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
                | ed-fi/surveyResponsePersonTargetAssociations |
                | ed-fi/surveySectionResponsePersonTargetAssociations |
                | ed-fi/surveySectionAggregateResponses |

    # E05: delete events of every survey row, children before parents, are readable for the allowed namespace only.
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
                | ed-fi/surveyResponsePersonTargetAssociations |
                | ed-fi/surveySectionResponsePersonTargetAssociations |
                | ed-fi/surveySectionAggregateResponses |

    # E07: identities are immutable on these resources, so authorized key-change windows are empty.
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
                | ed-fi/surveyResponsePersonTargetAssociations |
                | ed-fi/surveySectionResponsePersonTargetAssociations |
                | ed-fi/surveySectionAggregateResponses |
